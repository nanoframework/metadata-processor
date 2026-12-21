// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mono.Cecil;
using Mono.Cecil.Cil;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace nanoFramework.Tools.MetadataProcessor.Tests.Core.Tables
{
    // Types of another assembly that only a declaration refers to: minimizing has to keep their type references.
    [TestClass]
    public class nanoExternalGenericReferenceTests
    {
        private const TypeAttributes PublicClass = TypeAttributes.Public | TypeAttributes.Class;

        internal sealed class Fixture
        {
            private readonly AssemblyDefinition _mscorlib = TestObjectHelper.GetmscorlibAssemblyDefinition();
            private readonly LoadHintsAssemblyResolver _resolver;
            private readonly AssemblyDefinition _assembly;

            public Fixture()
            {
                _resolver = new LoadHintsAssemblyResolver(
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["mscorlib"] = _mscorlib.MainModule.FileName });

                _assembly = AssemblyDefinition.CreateAssembly(
                    new AssemblyNameDefinition("ExternalGenericReference", new Version(1, 0, 0, 0)),
                    "ExternalGenericReference",
                    new ModuleParameters { Kind = ModuleKind.Dll, AssemblyResolver = _resolver });
            }

            public ModuleDefinition Module => _assembly.MainModule;

            public TypeReference Import(string fullName)
            {
                return Module.ImportReference(_mscorlib.MainModule.GetType(fullName));
            }

            public GenericInstanceType Instance(string fullName, params TypeReference[] arguments)
            {
                var instance = new GenericInstanceType(Import(fullName));

                foreach (TypeReference argument in arguments)
                {
                    instance.GenericArguments.Add(argument);
                }

                return instance;
            }

            public TypeDefinition AddClass(string name, TypeReference baseType = null)
            {
                var type = new TypeDefinition("Fixture", name, PublicClass, baseType ?? Import("System.Object"));
                Module.Types.Add(type);

                return type;
            }

            public MethodDefinition AddStaticMethod(TypeDefinition type, string name, TypeReference returnType = null)
            {
                var method = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.Static, returnType ?? Module.TypeSystem.Void);
                type.Methods.Add(method);

                return method;
            }

            // M<T>() with an empty body, to be called with the type arguments of the test
            public MethodDefinition AddGenericMethod(TypeDefinition type, TypeReference returnType = null, TypeReference parameterType = null)
            {
                MethodDefinition method = AddStaticMethod(type, "M", returnType);
                method.GenericParameters.Add(new GenericParameter("T", method));

                if (parameterType != null)
                {
                    method.Parameters.Add(new ParameterDefinition(parameterType));
                }

                ILProcessor il = method.Body.GetILProcessor();

                if (returnType != null)
                {
                    il.Emit(OpCodes.Ldnull);
                }

                il.Emit(OpCodes.Ret);

                return method;
            }

            public void AddCall(TypeDefinition type, MethodDefinition genericMethod, TypeReference typeArgument)
            {
                var instance = new GenericInstanceMethod(genericMethod);
                instance.GenericArguments.Add(typeArgument);

                ILProcessor il = AddStaticMethod(type, "Caller").Body.GetILProcessor();

                if (genericMethod.Parameters.Count > 0)
                {
                    il.Emit(OpCodes.Ldnull);
                }

                il.Emit(OpCodes.Call, instance);

                if (genericMethod.ReturnType.MetadataType != MetadataType.Void)
                {
                    il.Emit(OpCodes.Pop);
                }

                il.Emit(OpCodes.Ret);
            }

            // writes the assembly and reads it back, so its metadata has the tokens of a compiled one, then minimizes
            // and writes it, the same sequence as the build does
            public nanoTablesContext Build()
            {
                using (var stream = new MemoryStream())
                {
                    _assembly.Write(stream);
                    stream.Position = 0;

                    var assemblyBuilder = new nanoAssemblyBuilder(
                        AssemblyDefinition.ReadAssembly(stream, new ReaderParameters { AssemblyResolver = _resolver, ReadingMode = ReadingMode.Immediate }),
                        false);

                    Write(assemblyBuilder);
                    assemblyBuilder.Minimize();
                    Write(assemblyBuilder);

                    return assemblyBuilder.TablesContext;
                }
            }

            private static void Write(nanoAssemblyBuilder assemblyBuilder)
            {
                TestObjectHelper.DoWithNanoBinaryWriter(
                    bw => nanoBinaryWriter.CreateLittleEndianBinaryWriter(bw),
                    (ms, bw, writer) => assemblyBuilder.Write(writer));
            }
        }

        private static void AssertTypeReferences(nanoTablesContext context, params string[] expected)
        {
            var actual = context.TypeReferencesTable.Items.Select(t => t.FullName).ToList();

            CollectionAssert.IsSubsetOf(expected, actual, string.Join(", ", actual));
        }

        [TestMethod]
        public void ImplementsList_OfClass_KeepsTheExternalGenericInterface()
        {
            var fixture = new Fixture();
            fixture.AddClass("C").Interfaces.Add(new InterfaceImplementation(
                fixture.Instance("System.Collections.Generic.IEnumerable`1", fixture.Module.TypeSystem.Int32)));

            AssertTypeReferences(fixture.Build(), "System.Collections.Generic.IEnumerable`1");
        }

        [TestMethod]
        public void ImplementsList_OfStruct_KeepsTheExternalGenericInterface()
        {
            var fixture = new Fixture();
            var type = new TypeDefinition("Fixture", "S", TypeAttributes.Public | TypeAttributes.SequentialLayout, fixture.Import("System.ValueType"));
            type.Interfaces.Add(new InterfaceImplementation(
                fixture.Instance("System.IEquatable`1", fixture.Module.TypeSystem.Int32)));
            fixture.Module.Types.Add(type);

            AssertTypeReferences(fixture.Build(), "System.IEquatable`1");
        }

        [TestMethod]
        public void ImplementsList_OfNestedType_KeepsTheExternalGenericInterface()
        {
            var fixture = new Fixture();
            var nested = new TypeDefinition(string.Empty, "Nested", TypeAttributes.NestedPublic, fixture.Import("System.Object"));
            nested.Interfaces.Add(new InterfaceImplementation(
                fixture.Instance("System.Collections.Generic.IEnumerable`1", fixture.Module.TypeSystem.Int32)));
            fixture.AddClass("Outer").NestedTypes.Add(nested);

            AssertTypeReferences(fixture.Build(), "System.Collections.Generic.IEnumerable`1");
        }

        [TestMethod]
        public void ImplementsList_WithNestedGenericArguments_KeepsAllTheTypes()
        {
            var fixture = new Fixture();
            GenericInstanceType argument = fixture.Instance(
                "System.Collections.Generic.KeyValuePair`2",
                fixture.Import("System.Version"),
                new ArrayType(fixture.Instance("System.Collections.Generic.List`1", fixture.Import("System.Guid"))));
            fixture.AddClass("C").Interfaces.Add(new InterfaceImplementation(
                fixture.Instance("System.Collections.Generic.IEnumerable`1", argument)));

            AssertTypeReferences(
                fixture.Build(),
                "System.Collections.Generic.IEnumerable`1",
                "System.Collections.Generic.KeyValuePair`2",
                "System.Collections.Generic.List`1",
                "System.Guid",
                "System.Version");
        }

        [TestMethod]
        public void ImplementsList_WithInheritedInterfaces_KeepsAllOfThem()
        {
            var fixture = new Fixture();
            TypeDefinition type = fixture.AddClass("C");

            // like the compiler, list the inherited interfaces too
            foreach (string name in new[] { "IList`1", "ICollection`1", "IEnumerable`1" })
            {
                type.Interfaces.Add(new InterfaceImplementation(
                    fixture.Instance("System.Collections.Generic." + name, fixture.Module.TypeSystem.Int32)));
            }

            AssertTypeReferences(
                fixture.Build(),
                "System.Collections.Generic.IList`1",
                "System.Collections.Generic.ICollection`1",
                "System.Collections.Generic.IEnumerable`1");
        }

        [TestMethod]
        public void ImplementsList_OverTypeParameter_KeepsTheExternalGenericInterface()
        {
            var fixture = new Fixture();
            TypeDefinition type = fixture.AddClass("C`1");
            var parameter = new GenericParameter("T", type);
            type.GenericParameters.Add(parameter);
            type.Interfaces.Add(new InterfaceImplementation(
                fixture.Instance("System.Collections.Generic.IEnumerable`1", parameter)));

            AssertTypeReferences(fixture.Build(), "System.Collections.Generic.IEnumerable`1");
        }

        [TestMethod]
        public void BaseType_ExternalGenericClass_IsKept()
        {
            var fixture = new Fixture();
            fixture.AddClass("C", fixture.Instance("System.Collections.Generic.List`1", fixture.Import("System.Version")));

            AssertTypeReferences(fixture.Build(), "System.Collections.Generic.List`1", "System.Version");
        }

        [TestMethod]
        public void GenericParameterConstraint_ExternalGenericInterface_IsKept()
        {
            var fixture = new Fixture();
            TypeDefinition type = fixture.AddClass("C`1");
            var parameter = new GenericParameter("T", type);
            parameter.Constraints.Add(new GenericParameterConstraint(
                fixture.Instance("System.IComparable`1", fixture.Import("System.Version"))));
            type.GenericParameters.Add(parameter);

            AssertTypeReferences(fixture.Build(), "System.IComparable`1", "System.Version");
        }

        [TestMethod]
        public void MethodTypeArgument_GenericInstance_KeepsItsArguments()
        {
            var fixture = new Fixture();
            TypeDefinition type = fixture.AddClass("C");

            fixture.AddCall(
                type,
                fixture.AddGenericMethod(type),
                fixture.Instance("System.Collections.Generic.IEnumerable`1", fixture.Import("System.Version")));

            AssertTypeReferences(fixture.Build(), "System.Collections.Generic.IEnumerable`1", "System.Version");
        }

        [TestMethod]
        public void MethodTypeArgument_Array_KeepsTheElementType()
        {
            var fixture = new Fixture();
            TypeDefinition type = fixture.AddClass("C");

            fixture.AddCall(type, fixture.AddGenericMethod(type), new ArrayType(fixture.Import("System.Version")));

            AssertTypeReferences(fixture.Build(), "System.Version");
        }

        // object, string and the primitive types are written in signatures without a type reference
        [DataTestMethod]
        [DataRow("object")]
        [DataRow("string")]
        [DataRow("int")]
        [DataRow("int[]")]
        public void GenericMethodCall_WithArrayParameterOfElementWithoutTypeReference_IsMinimized(string element)
        {
            var fixture = new Fixture();
            TypeDefinition type = fixture.AddClass("C");
            var parameterType = new ArrayType(Element(fixture, element));

            fixture.AddCall(type, fixture.AddGenericMethod(type, parameterType: parameterType), fixture.Module.TypeSystem.Int32);

            Assert.AreEqual(1, fixture.Build().MethodSpecificationTable.Items.Count());
        }

        [DataTestMethod]
        [DataRow("object")]
        [DataRow("string")]
        [DataRow("int")]
        [DataRow("int[]")]
        public void GenericMethodCall_WithArrayReturnOfElementWithoutTypeReference_IsMinimized(string element)
        {
            var fixture = new Fixture();
            TypeDefinition type = fixture.AddClass("C");
            var returnType = new ArrayType(Element(fixture, element));

            fixture.AddCall(type, fixture.AddGenericMethod(type, returnType), fixture.Module.TypeSystem.Int32);

            Assert.AreEqual(1, fixture.Build().MethodSpecificationTable.Items.Count());
        }

        // the external type is only the argument of the generic type whose member is used
        [DataTestMethod]
        [DataRow("constructor")]
        [DataRow("method")]
        [DataRow("generic method")]
        [DataRow("field")]
        public void MemberOfGenericInstance_KeepsItsArguments(string member)
        {
            var fixture = new Fixture();

            TypeDefinition box = fixture.AddClass("Box`1");
            box.GenericParameters.Add(new GenericParameter("T", box));

            var instance = new GenericInstanceType(box);
            instance.GenericArguments.Add(fixture.Instance("System.Collections.Generic.IEnumerable`1", fixture.Import("System.Version")));

            ILProcessor il = fixture.AddStaticMethod(fixture.AddClass("C"), "Caller").Body.GetILProcessor();

            switch (member)
            {
                case "constructor":
                    var constructor = new MethodDefinition(
                        ".ctor",
                        MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                        fixture.Module.TypeSystem.Void)
                    {
                        HasThis = true
                    };
                    constructor.Body.GetILProcessor().Emit(OpCodes.Ret);
                    box.Methods.Add(constructor);

                    il.Emit(OpCodes.Newobj, new MethodReference(".ctor", fixture.Module.TypeSystem.Void, instance) { HasThis = true });
                    il.Emit(OpCodes.Pop);
                    break;

                case "method":
                    fixture.AddStaticMethod(box, "Run").Body.GetILProcessor().Emit(OpCodes.Ret);

                    il.Emit(OpCodes.Call, new MethodReference("Run", fixture.Module.TypeSystem.Void, instance));
                    break;

                case "generic method":
                    var reference = new MethodReference("M", fixture.Module.TypeSystem.Void, instance);
                    reference.GenericParameters.Add(new GenericParameter("T", reference));
                    fixture.AddGenericMethod(box);

                    var call = new GenericInstanceMethod(reference);
                    call.GenericArguments.Add(fixture.Module.TypeSystem.Int32);

                    il.Emit(OpCodes.Call, call);
                    break;

                default:
                    var field = new FieldDefinition("Value", FieldAttributes.Public | FieldAttributes.Static, fixture.Module.TypeSystem.Int32);
                    box.Fields.Add(field);

                    il.Emit(OpCodes.Ldsfld, new FieldReference("Value", field.FieldType, instance));
                    il.Emit(OpCodes.Pop);
                    break;
            }

            il.Emit(OpCodes.Ret);

            AssertTypeReferences(fixture.Build(), "System.Collections.Generic.IEnumerable`1", "System.Version");
        }

        private static TypeReference Element(Fixture fixture, string name)
        {
            switch (name)
            {
                case "object":
                    return fixture.Module.TypeSystem.Object;
                case "string":
                    return fixture.Module.TypeSystem.String;
                case "int":
                    return fixture.Module.TypeSystem.Int32;
                default:
                    return new ArrayType(fixture.Module.TypeSystem.Int32);
            }
        }

        // the error report of minimizing describes tokens: it can't fail for one that is in no table
        [DataTestMethod]
        [DataRow(TokenType.TypeRef)]
        [DataRow(TokenType.TypeDef)]
        [DataRow(TokenType.Field)]
        [DataRow(TokenType.Method)]
        [DataRow(TokenType.AssemblyRef)]
        public void TokenToString_OfTokenWithoutTableEntry_ReturnsTheToken(TokenType tokenType)
        {
            var assemblyBuilder = new nanoAssemblyBuilder(TestObjectHelper.GetTestNFAppAssemblyDefinitionWithLoadHints(), false);
            var token = new MetadataToken(tokenType, 0xFFFF);

            object text = typeof(nanoAssemblyBuilder)
                .GetMethod("TokenToString", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(MetadataToken) }, null)
                .Invoke(assemblyBuilder, new object[] { token });

            Assert.AreEqual($"[0x{token.ToUInt32():X8}]", text);
        }
    }
}
