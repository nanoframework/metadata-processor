// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Fixture = nanoFramework.Tools.MetadataProcessor.Tests.Core.Tables.nanoExternalGenericReferenceTests.Fixture;

namespace nanoFramework.Tools.MetadataProcessor.Tests.Core.Tables
{
    // Generic catch types that nothing but the catch clause refers to.
    [TestClass]
    public class nanoCatchTypeTests
    {
        [DataTestMethod]
        [DataRow("Err<A>")]
        [DataRow("Err<Err<A[]>>")]
        [DataRow("method T")]
        [DataRow("type T")]
        [DataRow("Err<method T>")]
        [DataRow("Err<type T>")]
        [DataRow("external<A>")]
        [DataRow("external<external>")]
        public void CatchType_UsedOnlyByTheCatch_HasATypeSpec(string catchTypeName)
        {
            var fixture = new Fixture();

            TypeDefinition a = fixture.AddClass("A");
            TypeDefinition err = fixture.AddClass("Err`1");
            err.GenericParameters.Add(new GenericParameter("T", err));

            TypeDefinition type = fixture.AddClass("C`1");
            var typeParameter = new GenericParameter("T", type);
            type.GenericParameters.Add(typeParameter);

            MethodDefinition method = fixture.AddStaticMethod(type, "Catcher");
            var methodParameter = new GenericParameter("U", method);
            method.GenericParameters.Add(methodParameter);

            TypeReference catchType;

            switch (catchTypeName)
            {
                case "Err<A>":
                    catchType = Instance(err, a);
                    break;
                case "Err<Err<A[]>>":
                    catchType = Instance(err, Instance(err, new ArrayType(a)));
                    break;
                case "method T":
                    catchType = methodParameter;
                    break;
                case "type T":
                    catchType = typeParameter;
                    break;
                case "Err<method T>":
                    catchType = Instance(err, methodParameter);
                    break;
                case "Err<type T>":
                    catchType = Instance(err, typeParameter);
                    break;
                case "external<A>":
                    catchType = fixture.Instance("System.Collections.Generic.List`1", a);
                    break;
                default:
                    catchType = fixture.Instance("System.Collections.Generic.List`1", fixture.Import("System.Version"));
                    break;
            }

            AddCatch(method, catchType);

            nanoTablesContext context = fixture.Build();

            MethodDefinition minimized = context.MethodDefinitionTable.Items.Single(m => m.Name == "Catcher");
            TypeReference written = minimized.Body.ExceptionHandlers.Single().CatchType;

            ushort token = context.GetTypeReferenceId(written);
            Assert.AreEqual(NanoClrTable.TBL_TypeSpec, nanoTokenHelpers.DecodeTableIndex(token, nanoTokenHelpers.NanoTypeTokenTables));

            TypeReference row = context.TypeSpecificationsTable.TryGetTypeReferenceByIndex((ushort)(token & 0x3FFF));
            Assert.AreEqual(written.FullName, row.FullName);

            if (catchTypeName.StartsWith("external"))
            {
                CollectionAssert.Contains(
                    context.TypeReferencesTable.Items.Select(t => t.FullName).ToList(),
                    "System.Collections.Generic.List`1");
            }

            if (catchTypeName == "external<external>")
            {
                CollectionAssert.Contains(context.TypeReferencesTable.Items.Select(t => t.FullName).ToList(), "System.Version");
            }
        }

        private static GenericInstanceType Instance(TypeReference type, TypeReference argument)
        {
            var instance = new GenericInstanceType(type);
            instance.GenericArguments.Add(argument);

            return instance;
        }

        // try { } catch (catchType) { }
        private static void AddCatch(MethodDefinition method, TypeReference catchType)
        {
            ILProcessor il = method.Body.GetILProcessor();

            Instruction end = il.Create(OpCodes.Ret);
            Instruction tryStart = il.Create(OpCodes.Leave_S, end);
            Instruction handlerStart = il.Create(OpCodes.Pop);
            Instruction handlerEnd = il.Create(OpCodes.Leave_S, end);

            il.Append(tryStart);
            il.Append(handlerStart);
            il.Append(handlerEnd);
            il.Append(end);

            method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
            {
                CatchType = catchType,
                TryStart = tryStart,
                TryEnd = handlerStart,
                HandlerStart = handlerStart,
                HandlerEnd = end
            });
        }
    }
}
