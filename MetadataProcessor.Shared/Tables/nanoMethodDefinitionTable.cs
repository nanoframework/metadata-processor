// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Mono.Cecil;

namespace nanoFramework.Tools.MetadataProcessor
{
    /// <summary>
    /// Encapsulates logic for storing methods definitions list and writing
    /// this collected list into target assembly in .NET nanoFramework format.
    /// </summary>
    public sealed class nanoMethodDefinitionTable :
        nanoReferenceTableBase<MethodDefinition>
    {
        //////////////////////////////////////////////////////////////////////////////////////////////
        //////////////////////////////////////////////////////////////////////////////////////////////
        // <SYNC-WITH-NATIVE>                                                                       //
        // when updating this size here need to update matching define in nanoCLR_Types.h in native //
        private const int sizeOf_CLR_RECORD_METHODDEF = 19;
        //////////////////////////////////////////////////////////////////////////////////////////////
        //////////////////////////////////////////////////////////////////////////////////////////////

        /// <summary>
        /// Helper class for comparing two instances of <see cref="MethodDefinition"/> objects
        /// using <see cref="MethodDefinition.FullName"/> property as unique key for comparison.
        /// </summary>
        private sealed class MethodDefinitionComparer : IEqualityComparer<MethodDefinition>
        {
            /// <inheritdoc/>
            public bool Equals(MethodDefinition lhs, MethodDefinition rhs)
            {
                return lhs.MetadataToken.Equals(rhs.MetadataToken) && lhs.Name == rhs.Name;
            }

            /// <inheritdoc/>
            public int GetHashCode(MethodDefinition that)
            {
                return that.MetadataToken.GetHashCode();
            }
        }

        public NanoClrTable TableIndex => NanoClrTable.TBL_MethodDef;

        /// <summary>
        /// Gets the value to be written in the RVA field of a method definition:
        /// the native slot for native methods, the byte code offset otherwise (0xFFFF for methods without body).
        /// </summary>
        /// <param name="context">Assembly tables context.</param>
        /// <param name="method">Method definition.</param>
        public static ushort GetRva(
            nanoTablesContext context,
            MethodDefinition method)
        {
            if (context.NativeContract != null &&
                context.NativeContract.TryGetSlot(method, out ushort slot))
            {
                return slot;
            }

            return context.ByteCodeTable.GetMethodRva(method);
        }

        /// <summary>
        /// Creates new instance of <see cref="nanoMethodDefinitionTable"/> object.
        /// </summary>
        /// <param name="items">List of methods definitions in Mono.Cecil format.</param>
        /// <param name="context">
        /// Assembly tables context - contains all tables used for building target assembly.
        /// </param>
        public nanoMethodDefinitionTable(
            IEnumerable<MethodDefinition> items,
            nanoTablesContext context)
            : base(items, new MethodDefinitionComparer(), context)
        {
        }

        /// <summary>
        /// Gets method reference identifier (if method is defined inside target assembly).
        /// </summary>
        /// <param name="methodDefinition">Method definition in Mono.Cecil format.</param>
        /// <param name="referenceId">Method definition reference identifier for filling.</param>
        /// <returns>Returns <c>true</c> if item found, otherwise returns <c>false</c>.</returns>
        public bool TryGetMethodReferenceId(
            MethodDefinition methodDefinition,
            out ushort referenceId)
        {
            return TryGetIdByValue(methodDefinition, out referenceId);
        }

        /// <inheritdoc/>
        protected override void WriteSingleItem(
            nanoBinaryWriter writer,
            MethodDefinition item)
        {

            if (!_context.MinimizeComplete)
            {
                return;
            }

            var writerStartPosition = writer.BaseStream.Position;

            // Name
            WriteStringReference(writer, item.Name);

            // RVA (native slot for native methods)
            writer.WriteUInt16(GetRva(_context, item));

            // Flags
            writer.WriteUInt32(GetFlags(item, _context));

            var parametersCount = item.Parameters.Count;
            if (!item.IsStatic)
            {
                ++parametersCount; // add implicit 'this' pointer into non-static methods
            }

            // RetVal
            _context.SignaturesTable.WriteDataType(item.ReturnType, writer, false, false, false);

            if (item.ReturnType is TypeSpecification)
            {
                // developer note
                // This check is wrong. A TypeSpecification is showing when the return type it's an array which is OK.
                // Requires further investigation to evaluate what's the correct condition required to add an entry to the Type Specifications Table

                //if (!item.ReturnType.GetElementType().IsPrimitive &&
                //    item.ReturnType.GetElementType().FullName != "System.Object")
                //{
                //    _context.TypeSpecificationsTable.GetOrCreateTypeSpecificationId(item.ReturnType);
                //}
            }

            // ArgumentsCount
            writer.WriteByte(ToByteCount(item, "arguments count", parametersCount));

            // LocalsCount
            writer.WriteByte(ToByteCount(item, "local variables count", item.HasBody ? item.Body.Variables.Count : 0));

            // LengthEvalStack
            writer.WriteByte(ToByteCount(item, "evaluation stack depth", CodeWriter.CalculateStackSize(item.Body)));

            var methodSignature = _context.SignaturesTable.GetOrCreateSignatureId(item);

            // Locals signature
            if (item.HasBody)
            {
                writer.WriteUInt16(_context.SignaturesTable.GetOrCreateSignatureId(item.Body.Variables));
            }
            else
            {
                if (item.IsAbstract ||
                    item.IsRuntime ||
                    item.IsInternalCall)
                {
                    writer.WriteUInt16(0x0000);
                }
                else
                {
                    writer.WriteUInt16(0xFFFF);
                }
            }

            ushort genericParamRefId = 0xFFFF;

            if (TryGetExplicitOverrideOwner(item, _context, out ushort ownerId))
            {
                // TypeSpec of the generic interface instance, the CLR finds the generic parameters of the method by owner
                genericParamRefId = ownerId;
            }
            else if (item.HasGenericParameters)
            {
                // no need to check if it's found
                _context.GenericParamsTable.TryGetParameterId(item.GenericParameters.FirstOrDefault(), out genericParamRefId);
            }

            // FirstGenericParam
            writer.WriteUInt16(genericParamRefId);

            // GenericParamCount
            writer.WriteByte((byte)item.GenericParameters.Count);

            // Signature
            writer.WriteUInt16(methodSignature);

            var writerEndPosition = writer.BaseStream.Position;

            Debug.Assert((writerEndPosition - writerStartPosition) == sizeOf_CLR_RECORD_METHODDEF);
        }

        private static byte ToByteCount(
            MethodDefinition method,
            string countName,
            int count)
        {
            if (count > byte.MaxValue)
            {
                throw new InvalidOperationException($"Fatal error processing '{method.DeclaringType.FullName}::{method.Name}', {countName} ({count}) exceeds maximum supported (255).");
            }

            return (byte)count;
        }

        /// <summary>
        /// Gets the TypeSpec of the generic interface instance that <paramref name="method"/> explicitly implements
        /// (the declaration of its <c>.override</c>), so the CLR doesn't have to guess it from the method name.
        /// </summary>
        /// <param name="method">Method definition.</param>
        /// <param name="context">Assembly tables context.</param>
        /// <param name="ownerId">TypeSpec identifier of the interface instance.</param>
        /// <returns><c>true</c> if the method implements a method of a generic interface instance.</returns>
        internal static bool TryGetExplicitOverrideOwner(
            MethodDefinition method,
            nanoTablesContext context,
            out ushort ownerId)
        {
            ownerId = 0xFFFF;

            if (!method.HasOverrides)
            {
                return false;
            }

            if (method.Overrides.Count > 1)
            {
                throw new ArgumentException($"Method '{method.FullName}' implements more than one interface method, which isn't supported.");
            }

            if (!(method.Overrides[0].DeclaringType is GenericInstanceType))
            {
                return false;
            }

            return context.TypeSpecificationsTable.TryGetTypeReferenceId(method.Overrides[0].DeclaringType, out ownerId);
        }

        /// <summary>
        /// Gets the flags of a method definition.
        /// </summary>
        /// <param name="method">Method definition.</param>
        /// <param name="context">
        /// Assembly tables context. Required to set MD_Native (native methods are only known through the native contract).
        /// When <c>null</c> MD_Native is never set.
        /// </param>
        public static uint GetFlags(
            MethodDefinition method,
            nanoTablesContext context = null)
        {
            const uint MD_Scope_Private = 0x00000001; // Accessible only by the parent type.
            const uint MD_Scope_FamANDAssem = 0x00000002; // Accessible by sub-types only in this Assembly.
            const uint MD_Scope_Assem = 0x00000003; // Accessibly by anyone in the Assembly.
            const uint MD_Scope_Family = 0x00000004; // Accessible only by type and sub-types.
            const uint MD_Scope_FamORAssem = 0x00000005; // Accessibly by sub-types anywhere, plus anyone in assembly.
            const uint MD_Scope_Public = 0x00000006; // Accessibly by anyone who has visibility to this scope.

            const uint MD_Static = 0x00000010; // Defined on type, else per instance.
            const uint MD_Final = 0x00000020; // Method may not be overridden.
            const uint MD_Virtual = 0x00000040; // Method virtual.
            const uint MD_HideBySig = 0x00000080; // Method hides by name+sig, else just by name.

            const uint MD_ReuseSlot = 0x00000000; // The default.
            const uint MD_NewSlot = 0x00000100; // Method always gets a new slot in the vtable.
            const uint MD_Abstract = 0x00000200; // Method does not provide an implementation.
            const uint MD_SpecialName = 0x00000400; // Method is special.  Name describes how.
#pragma warning disable CS0219 // Keep unused flags in sync with native CLR_RECORD_METHODDEF.
            const uint MD_NativeProfiled = 0x00000800;
#pragma warning restore CS0219

            const uint MD_Constructor = 0x00001000;
            const uint MD_StaticConstructor = 0x00002000;
            const uint MD_Finalizer = 0x00004000;
            const uint MD_Native = 0x00008000; // Method implemented in native code. RVA holds the native slot instead of a byte code offset.

            const uint MD_DelegateConstructor = 0x00010000;
            const uint MD_DelegateInvoke = 0x00020000;
            const uint MD_DelegateBeginInvoke = 0x00040000;
            const uint MD_DelegateEndInvoke = 0x00080000;

            const uint MD_IsGenericInstance = 0x00100000;
            const uint MD_ContainsGenericParameter = 0x00200000;
            const uint MD_ExplicitOverride = 0x00400000; // FirstGenericParam holds the TypeSpec of the generic interface instance.

            const uint MD_Synchronized = 0x01000000;
#pragma warning disable CS0219 // Keep unused flags in sync with native CLR_RECORD_METHODDEF.
            const uint MD_GloballySynchronized = 0x02000000;
            const uint MD_Patched = 0x04000000;
#pragma warning restore CS0219
            const uint MD_EntryPoint = 0x08000000;

#pragma warning disable CS0219 // Keep unused flags in sync with native CLR_RECORD_METHODDEF.
            const uint MD_RequireSecObject = 0x10000000; // Method calls another method containing security code.
            const uint MD_HasSecurity = 0x20000000; // Method has security associated with it.
#pragma warning restore CS0219
            const uint MD_HasExceptionHandlers = 0x40000000;
            const uint MD_HasAttributes = 0x80000000;

            uint flag = 0;
            if (method.IsPrivate)
            {
                flag = MD_Scope_Private;
            }
            else if (method.IsFamilyAndAssembly)
            {
                flag = MD_Scope_FamANDAssem;
            }
            else if (method.IsFamilyOrAssembly)
            {
                flag = MD_Scope_FamORAssem;
            }
            else if (method.IsAssembly)
            {
                flag = MD_Scope_Assem;
            }
            else if (method.IsFamily)
            {
                flag = MD_Scope_Family;
            }
            else if (method.IsPublic)
            {
                flag = MD_Scope_Public;
            }

            if (method.IsStatic)
            {
                flag |= MD_Static;
            }
            if (method.IsFinal)
            {
                flag |= MD_Final;
            }
            if (method.IsVirtual)
            {
                flag |= MD_Virtual;
            }
            if (method.IsHideBySig)
            {
                flag |= MD_HideBySig;
            }

            if (method.IsReuseSlot)
            {
                flag |= MD_ReuseSlot;
            }
            if (method.IsNewSlot)
            {
                flag |= MD_NewSlot;
            }
            if (method.IsAbstract)
            {
                flag |= MD_Abstract;
            }
            if (method.IsSpecialName)
            {
                flag |= MD_SpecialName;
            }

            if (method.IsConstructor)
            {
                flag |= (method.IsStatic ? MD_StaticConstructor : MD_Constructor);
            }

            if (method.Name == "Finalize"
               && method.ReturnType.FullName == "System.Void"
               && method.Parameters.Count == 0)
            {
                flag |= MD_Finalizer;
            }

            if (method.IsSynchronized)
            {
                flag |= MD_Synchronized;
            }
            if (method.HasCustomAttributes)
            {
                // TODO
                // parse special attributes: NativeProfiler, GloballySynchronized
                flag |= MD_HasAttributes;
            }

            if (method.Module != null &&
                method == method.Module.EntryPoint)
            {
                flag |= MD_EntryPoint;
            }

            if (method.HasBody && method.Body.HasExceptionHandlers)
            {
                flag |= MD_HasExceptionHandlers;
            }

            if (method.DeclaringType != null)
            {
                var baseType = method.DeclaringType.BaseType;
                if (baseType != null && baseType.FullName == "System.MulticastDelegate")
                {
                    if (method.IsConstructor)
                    {
                        flag |= MD_DelegateConstructor;
                    }
                    else if (method.Name == "Invoke")
                    {
                        flag |= MD_DelegateInvoke;
                    }
                    else if (method.Name == "BeginInvoke")
                    {
                        flag |= MD_DelegateBeginInvoke;
                    }
                    else if (method.Name == "EndInvoke")
                    {
                        flag |= MD_DelegateEndInvoke;
                    }
                }
            }

            if (method.ContainsGenericParameter)
            {
                flag |= MD_ContainsGenericParameter;
            }

            if (method.IsGenericInstance)
            {
                flag |= MD_IsGenericInstance;
            }

            if (context != null &&
                TryGetExplicitOverrideOwner(method, context, out _))
            {
                flag |= MD_ExplicitOverride;
            }

            if (context?.NativeContract != null &&
                context.NativeContract.TryGetSlot(method, out _))
            {
                flag |= MD_Native;
            }

            return flag;
        }
    }
}
