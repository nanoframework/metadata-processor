// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Fixture = nanoFramework.Tools.MetadataProcessor.Tests.Core.Tables.nanoExternalGenericReferenceTests.Fixture;

namespace nanoFramework.Tools.MetadataProcessor.Tests.Core.Tables
{
    [TestClass]
    public class nanoMethodCountLimitTests
    {
        private const string Arguments = "arguments count";
        private const string Locals = "local variables count";
        private const string EvalStack = "evaluation stack depth";

        [DataTestMethod]
        [DataRow(Arguments)]
        [DataRow(Locals)]
        [DataRow(EvalStack)]
        public void Method_WithMaximumCount_IsWritten(string countName)
        {
            Build(countName, 255, false);
        }

        [DataTestMethod]
        [DataRow(Arguments)]
        [DataRow(Locals)]
        [DataRow(EvalStack)]
        public void Method_OverMaximumCount_FailsTheBuild(string countName)
        {
            var exception = Assert.ThrowsExactly<InvalidOperationException>(() => Build(countName, 256, false));

            Assert.AreEqual(
                $"Fatal error processing 'Fixture.C::Big', {countName} (256) exceeds maximum supported (255).",
                exception.Message);
        }

        [TestMethod]
        public void InstanceMethod_ArgumentsCount_IncludesThis()
        {
            Build(Arguments, 255, true);

            Assert.ThrowsExactly<InvalidOperationException>(() => Build(Arguments, 256, true));
        }

        [TestMethod]
        public void EvalStackDepth_IgnoresExclusivePaths()
        {
            BuildBody((method, il) =>
            {
                Instruction[] cases = new Instruction[300];

                for (int i = 0; i < cases.Length; i++)
                {
                    cases[i] = il.Create(OpCodes.Ldc_I4_0);
                }

                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Switch, cases);
                il.Emit(OpCodes.Ret);

                foreach (Instruction item in cases)
                {
                    il.Append(item);
                    il.Emit(OpCodes.Ret);
                }
            });
        }

        [TestMethod]
        public void EvalStackDepth_IsCarriedOverForwardBranch()
        {
            var exception = Assert.ThrowsExactly<InvalidOperationException>(() => BuildBody((method, il) =>
            {
                Instruction target = il.Create(OpCodes.Nop);

                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Br_S, target);
                il.Append(target);

                for (int i = 0; i < 254; i++)
                {
                    il.Emit(OpCodes.Ldc_I4_0);
                }

                il.Emit(OpCodes.Ret);
            }));

            StringAssert.Contains(exception.Message, $"{EvalStack} (256)");
        }

        [TestMethod]
        public void EvalStackDepth_CountsExceptionInCatchHandler()
        {
            var exception = Assert.ThrowsExactly<InvalidOperationException>(() => BuildBody((method, il) =>
            {
                Instruction tryStart = il.Create(OpCodes.Nop);
                Instruction handlerStart = il.Create(OpCodes.Ldc_I4_0);
                Instruction end = il.Create(OpCodes.Ret);

                il.Append(tryStart);
                il.Emit(OpCodes.Leave, end);
                il.Append(handlerStart);

                for (int i = 1; i < 255; i++)
                {
                    il.Emit(OpCodes.Ldc_I4_0);
                }

                il.Emit(OpCodes.Leave, end);
                il.Append(end);

                method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
                {
                    CatchType = method.Module.TypeSystem.Object,
                    TryStart = tryStart,
                    TryEnd = handlerStart,
                    HandlerStart = handlerStart,
                    HandlerEnd = end
                });
            }));

            StringAssert.Contains(exception.Message, $"{EvalStack} (256)");
        }

        private static void BuildBody(Action<MethodDefinition, ILProcessor> emit)
        {
            var fixture = new Fixture();
            MethodDefinition method = fixture.AddStaticMethod(fixture.AddClass("C"), "Big");

            emit(method, method.Body.GetILProcessor());

            fixture.Build();
        }

        private static void Build(string countName, int count, bool isInstance)
        {
            var fixture = new Fixture();
            MethodDefinition method = fixture.AddStaticMethod(fixture.AddClass("C"), "Big");
            method.IsStatic = !isInstance;

            ILProcessor il = method.Body.GetILProcessor();

            switch (countName)
            {
                case Arguments:
                    for (int i = isInstance ? 1 : 0; i < count; i++)
                    {
                        method.Parameters.Add(new ParameterDefinition(fixture.Module.TypeSystem.Int32));
                    }

                    break;

                case Locals:
                    method.Body.InitLocals = true;

                    for (int i = 0; i < count; i++)
                    {
                        method.Body.Variables.Add(new VariableDefinition(fixture.Module.TypeSystem.Int32));
                    }

                    break;

                default:
                    for (int i = 0; i < count; i++)
                    {
                        il.Emit(OpCodes.Ldc_I4_0);
                    }

                    for (int i = 0; i < count; i++)
                    {
                        il.Emit(OpCodes.Pop);
                    }

                    break;
            }

            il.Emit(OpCodes.Ret);

            fixture.Build();
        }
    }
}
