// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Original work from Oleg Rakhmatulin.

using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace nanoFramework.Tools.MetadataProcessor
{

    /// <summary>
    /// Encapsulates logic related for writing correct byte code and calculating stack size.
    /// </summary>
    /// <remarks>
    /// This class initially copy-pasted from Mono.Cecil codebase but changed a lot.
    /// </remarks>
	internal sealed class CodeWriter
    {
        /// <summary>
        /// Original method body information in Mono.Cecil format.
        /// </summary>
        private readonly MethodBody _body;

        /// <summary>
        /// Binary writer for writing byte code in correct endianess.
        /// </summary>
	    private readonly nanoBinaryWriter _writer;

        /// <summary>
        /// String literals table (used for obtaining string literal ID).
        /// </summary>
        private readonly nanoStringTable _stringTable;

        /// <summary>
        /// Assembly tables context - contains all tables used for building target assembly.
        /// </summary>
        private readonly nanoTablesContext _context;

        /// <summary>
        /// Creates new instance of <see cref="Mono.Cecil.Cil.CodeWriter"/> object.
        /// </summary>
        /// <param name="method">Original method body in Mono.Cecil format.</param>
        /// <param name="writer">Binary writer for writing byte code in correct endianess.</param>
        /// <param name="stringTable">String references table (for obtaining string ID).</param>
        /// <param name="context">
        /// Assembly tables context - contains all tables used for building target assembly.
        /// </param>
        public CodeWriter(
            MethodDefinition method,
            nanoBinaryWriter writer,
            nanoStringTable stringTable,
            nanoTablesContext context)
        {
            _stringTable = stringTable;

            _body = method.Body;
            _context = context;
            _writer = writer;
        }

        /// <summary>
        /// Writes method body into binary writer originally passed into constructor.
        /// </summary>
        public void WriteMethodBody()
        {
            foreach (var instruction in _body.Instructions)
            {
                WriteOpCode(instruction.OpCode);
                WriteOperand(instruction);
            }

            WriteExceptionsTable();
        }

        /// <summary>
        /// Fixes instructions offsets according .NET nanoFramework operands sizes.
        /// </summary>
        /// <param name="methodDefinition">Target method for fixing offsets</param>
        /// <param name="stringTable">String table for populating strings from method.</param>
        public static IEnumerable<Tuple<uint, uint>> PreProcessMethod(
            MethodDefinition methodDefinition,
            nanoStringTable stringTable)
        {
            if (!methodDefinition.HasBody)
            {
                yield break;
            }

            var offset = 0;
            var offsetChanged = true;
            foreach (var instruction in methodDefinition.Body.Instructions)
            {
                if (offset != 0)
                {
                    if (offsetChanged)
                    {
                        yield return new Tuple<uint, uint>(
                            (uint)instruction.Offset, (uint)(instruction.Offset + offset));
                        offsetChanged = false;
                    }
                    instruction.Offset += offset;
                }

                switch (instruction.OpCode.OperandType)
                {
                    case OperandType.InlineSwitch:
                        var targets = (Instruction[])instruction.Operand;
                        offset -= 3; // One bye used instead of Int32
                        offset -= 2 * targets.Length; // each target use Int16 instead of Int32
                        offsetChanged = true;
                        break;
                    case OperandType.InlineString:
                        stringTable.GetOrCreateStringLiteralId((string)instruction.Operand);
                        offset -= 2;
                        offsetChanged = true;
                        break;
                    case OperandType.InlineMethod:
                    case OperandType.InlineField:
                    case OperandType.InlineType:
                    case OperandType.InlineBrTarget:
                        // In full .NET these instructions followed by double word operand
                        // but in .NET nanoFramework these instruction's operand are word
                        offset -= 2;
                        offsetChanged = true;
                        break;
                }
            }
        }

        /// <summary>
        /// Calculates method stack size for passed <paramref name="methodBody"/> method.
        /// </summary>
        /// <param name="methodBody">Method body in Mono.Cecil format.</param>
        /// <returns>Maximal evaluated stack size for passed method body.</returns>
	    public static int CalculateStackSize(
            MethodBody methodBody)
        {
            if (methodBody == null)
            {
                return 0;
            }

            var depths = new Dictionary<Instruction, int>();
            var pending = new Stack<Instruction>();
            var maxSize = 0;

            void Visit(Instruction next, int depth)
            {
                if (next != null && !depths.ContainsKey(next))
                {
                    depths.Add(next, depth);
                    pending.Push(next);
                    maxSize = Math.Max(maxSize, depth);
                }
            }

            Visit(methodBody.Instructions.FirstOrDefault(), 0);

            foreach (var handler in methodBody.ExceptionHandlers)
            {
                // catch and filter blocks start with the exception on the stack
                var hasException = handler.HandlerType == ExceptionHandlerType.Catch ||
                    handler.HandlerType == ExceptionHandlerType.Filter;

                Visit(handler.FilterStart, 1);
                Visit(handler.HandlerStart, hasException ? 1 : 0);
            }

            while (pending.Count > 0)
            {
                var instruction = pending.Pop();
                var size = depths[instruction];

                switch (instruction.OpCode.Code)
                {
                    case Code.Newobj:
                    {
                        var method = (MethodReference)instruction.Operand;
                        size -= method.Parameters.Count;
                    }
                    break;

                    case Code.Callvirt:
                    case Code.Call:
                    {
                        var method = (MethodReference)instruction.Operand;
                        if (method.HasThis)
                        {
                            --size;
                        }
                        size -= method.Parameters.Count;
                        if (method.ReturnType.FullName != "System.Void")
                        {
                            ++size;
                        }
                    }
                    break;
                }

                size = CorrectStackDepthByPushes(instruction, size);
                size = CorrectStackDepthByPops(instruction, size);

                maxSize = Math.Max(maxSize, size);

                switch (instruction.OpCode.FlowControl)
                {
                    case FlowControl.Return:
                    case FlowControl.Throw:
                        break;

                    case FlowControl.Branch:
                        var isLeave = instruction.OpCode.Code == Code.Leave || instruction.OpCode.Code == Code.Leave_S;
                        Visit((Instruction)instruction.Operand, isLeave ? 0 : size);
                        break;

                    default:
                        if (instruction.Operand is Instruction target)
                        {
                            Visit(target, size);
                        }
                        else if (instruction.Operand is Instruction[] targets)
                        {
                            foreach (var item in targets)
                            {
                                Visit(item, size);
                            }
                        }

                        Visit(instruction.Next, size);
                        break;
                }
            }

            return maxSize;
        }

        private static int CorrectStackDepthByPushes(
            Instruction instruction,
            int size)
        {
            switch (instruction.OpCode.StackBehaviourPush)
            {
                case StackBehaviour.Push1:
                case StackBehaviour.Pushi:
                case StackBehaviour.Pushi8:
                case StackBehaviour.Pushr4:
                case StackBehaviour.Pushr8:
                case StackBehaviour.Pushref:
                    ++size;
                    break;
                case StackBehaviour.Push1_push1:
                    size += 2;
                    break;
            }
            return size;
        }

        private static int CorrectStackDepthByPops(
            Instruction instruction,
            int size)
        {
            switch (instruction.OpCode.StackBehaviourPop)
            {
                case StackBehaviour.Pop1:
                case StackBehaviour.Popi:
                case StackBehaviour.Popref:
                    --size;
                    break;
                case StackBehaviour.Pop1_pop1:
                case StackBehaviour.Popi_pop1:
                case StackBehaviour.Popi_popi:
                case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4:
                case StackBehaviour.Popi_popr8:
                case StackBehaviour.Popref_pop1:
                case StackBehaviour.Popref_popi:
                    size -= 2;
                    break;
                case StackBehaviour.Popi_popi_popi:
                case StackBehaviour.Popref_popi_popi:
                case StackBehaviour.Popref_popi_popi8:
                case StackBehaviour.Popref_popi_popr4:
                case StackBehaviour.Popref_popi_popr8:
                case StackBehaviour.Popref_popi_popref:
                    size -= 3;
                    break;
            }
            return size;
        }

        private void WriteExceptionsTable()
        {
            if (!_body.HasExceptionHandlers)
            {
                return;
            }

            foreach (var handler in _body.ExceptionHandlers
                .OrderBy(item => item.HandlerStart.Offset))
            {
                switch (handler.HandlerType)
                {
                    case ExceptionHandlerType.Catch:
                        _writer.WriteUInt16(0x0000);
                        _writer.WriteUInt16(_context.GetTypeReferenceId(handler.CatchType));
                        break;
                    case ExceptionHandlerType.Fault:
                        _writer.WriteUInt16(0x0001);
                        _writer.WriteUInt16(0x0000);
                        break;
                    case ExceptionHandlerType.Finally:
                        _writer.WriteUInt16(0x0002);
                        _writer.WriteUInt16(0x0000);
                        break;
                    case ExceptionHandlerType.Filter:
                        _writer.WriteUInt16(0x0003);
                        _writer.WriteUInt16((ushort)handler.FilterStart.Offset);
                        break;
                }

                _writer.WriteUInt16((ushort)handler.TryStart.Offset);
                _writer.WriteUInt16((ushort)handler.TryEnd.Offset);
                _writer.WriteUInt16((ushort)handler.HandlerStart.Offset);
                if (handler.HandlerEnd == null)
                {
                    _writer.WriteUInt16((ushort)_body.Instructions.Last().Offset);
                }
                else
                {
                    _writer.WriteUInt16((ushort)handler.HandlerEnd.Offset);
                }
            }

            _writer.WriteByte((byte)_body.ExceptionHandlers.Count);
        }

        private void WriteOpCode(
            OpCode opcode)
        {
            if (opcode.Size == 1)
            {
                _writer.WriteByte(opcode.Op2);
            }
            else
            {
                _writer.WriteByte(opcode.Op1);
                _writer.WriteByte(opcode.Op2);
            }
        }

        private void WriteOperand(
            Instruction instruction)
        {
            var opcode = instruction.OpCode;
            var operandType = opcode.OperandType;

            if (operandType == OperandType.InlineNone)
            {
                return;
            }

            var operand = instruction.Operand;
            if (operand == null)
            {
                throw new ArgumentException();
            }

            switch (operandType)
            {
                case OperandType.InlineSwitch:
                {
                    var targets = (Instruction[])operand;
                    _writer.WriteByte((byte)targets.Length);
                    var diff = instruction.Offset + opcode.Size + 2 * targets.Length + 1;
                    foreach (var item in targets)
                    {
                        _writer.WriteInt16((short)(GetTargetOffset(item) - diff));
                    }
                    break;
                }
                case OperandType.ShortInlineBrTarget:
                {
                    var target = (Instruction)operand;
                    _writer.WriteSByte((sbyte)
                        (GetTargetOffset(target) - (instruction.Offset + opcode.Size + 1)));
                    break;
                }
                case OperandType.InlineBrTarget:
                {
                    var target = (Instruction)operand;
                    _writer.WriteInt16((short)
                        (GetTargetOffset(target) - (instruction.Offset + opcode.Size + 2)));
                    break;
                }
                case OperandType.ShortInlineVar:
                    _writer.WriteByte((byte)GetVariableIndex((VariableDefinition)operand));
                    break;
                case OperandType.ShortInlineArg:
                    _writer.WriteByte((byte)GetParameterIndex((ParameterDefinition)operand));
                    break;
                case OperandType.InlineVar:
                    _writer.WriteInt16((short)GetVariableIndex((VariableDefinition)operand));
                    break;
                case OperandType.InlineArg:
                    _writer.WriteInt16((short)GetParameterIndex((ParameterDefinition)operand));
                    break;
                case OperandType.InlineSig:
                    // TODO: implement this properly after finding when such code is generated
                    //WriteMetadataToken (GetStandAloneSignature ((CallSite) operand));
                    break;
                case OperandType.ShortInlineI:
                    if (opcode == OpCodes.Ldc_I4_S)
                    {
                        _writer.WriteSByte((sbyte)operand);
                    }
                    else
                    {
                        _writer.WriteByte((byte)operand);
                    }
                    break;
                case OperandType.InlineI:
                    _writer.WriteInt32((int)operand);
                    break;
                case OperandType.InlineI8:
                    _writer.WriteInt64((long)operand);
                    break;
                case OperandType.ShortInlineR:
                    _writer.WriteSingle((float)operand);
                    break;
                case OperandType.InlineR:
                    _writer.WriteDouble((double)operand);
                    break;
                case OperandType.InlineString:
                    var stringReferenceId = _stringTable.GetOrCreateStringLiteralId((string)operand);
                    _writer.WriteUInt16(stringReferenceId);
                    break;
                case OperandType.InlineMethod:
                    _writer.WriteUInt16(_context.GetMethodReferenceId((MemberReference)operand));
                    break;
                case OperandType.InlineType:
                    _writer.WriteUInt16(_context.GetTypeReferenceId((TypeReference)operand));
                    break;
                case OperandType.InlineField:
                    _writer.WriteUInt16(_context.GetFieldReferenceId((FieldReference)operand));
                    break;
                case OperandType.InlineTok:
                    _writer.WriteUInt32(_context.GetMetadataToken((IMetadataTokenProvider)operand));
                    break;
                default:
                    throw new ArgumentException();
            }
        }

        private int GetTargetOffset(
            Instruction instruction)
        {
            if (instruction == null)
            {
                var last = _body.Instructions[_body.Instructions.Count - 1];
                return last.Offset + last.GetSize();
            }

            return instruction.Offset;
        }

        private static int GetVariableIndex(
            VariableDefinition variable)
        {
            return variable.Index;
        }

        private int GetParameterIndex(
            ParameterDefinition parameter)
        {
            if (_body.Method.HasThis)
            {
                if (parameter == _body.ThisParameter)
                    return 0;

                return parameter.Index + 1;
            }

            return parameter.Index;
        }
    }
}
