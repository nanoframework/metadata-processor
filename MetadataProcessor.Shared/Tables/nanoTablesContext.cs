// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Original work from Oleg Rakhmatulin.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Mono.Cecil;
using nanoFramework.Tools.MetadataProcessor.Core.Extensions;

namespace nanoFramework.Tools.MetadataProcessor
{
    public sealed class nanoTablesContext
    {
        internal readonly bool _verbose;

        private static readonly HashSet<string> s_defaultIgnoringAttributes = new HashSet<string>(StringComparer.Ordinal)
            {
                // Assembly-level attributes
                "System.Reflection.AssemblyFileVersionAttribute",
                "System.Runtime.InteropServices.ComVisibleAttribute",
                "System.Runtime.InteropServices.GuidAttribute",

                // Compiler-specific attributes
                "System.ParamArrayAttribute",
                "System.SerializableAttribute",
                "System.NonSerializedAttribute",
                "System.Runtime.InteropServices.StructLayoutAttribute",
                "System.Runtime.InteropServices.LayoutKind",
                "System.Runtime.InteropServices.OutAttribute",
                "System.Runtime.CompilerServices.ExtensionAttribute",
                "System.Runtime.CompilerServices.MethodImplAttribute",
                "System.Runtime.CompilerServices.NullableAttribute",
                "System.Runtime.CompilerServices.NullableContextAttribute",
                "System.Runtime.CompilerServices.InternalsVisibleToAttribute",
                "System.Runtime.CompilerServices.IndexerNameAttribute",
                "System.Runtime.CompilerServices.MethodImplOptions",
                "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
                "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
                "System.Runtime.CompilerServices.InlineArrayAttribute",
                "System.Reflection.FieldNoReflectionAttribute",

                // Roslyn compiler-synthesized embedded attributes (not meaningful at runtime)
                "Microsoft.CodeAnalysis.EmbeddedAttribute",

                // Debugger-specific attributes
                "System.Diagnostics.DebuggableAttribute",
                "System.Diagnostics.DebuggerBrowsableAttribute",
                "System.Diagnostics.DebuggerBrowsableState",
                "System.Diagnostics.DebuggerHiddenAttribute",
                "System.Diagnostics.DebuggerNonUserCodeAttribute",
                "System.Diagnostics.DebuggerStepThroughAttribute",
                "System.Diagnostics.DebuggerDisplayAttribute",

                // Compile-time attributes
                "System.AttributeUsageAttribute",
                "System.CLSCompliantAttribute",
                "System.FlagsAttribute",
                "System.ObsoleteAttribute",
                "System.Diagnostics.ConditionalAttribute",

                // Intellisense filtering attributes
                "System.ComponentModel.EditorBrowsableAttribute",

                // Not supported
                "System.Reflection.DefaultMemberAttribute",

                // Not supported attributes
                "System.MTAThreadAttribute",
                "System.STAThreadAttribute",
            };

        internal static HashSet<string> IgnoringAttributes { get; private set; } = new HashSet<string>(s_defaultIgnoringAttributes, StringComparer.Ordinal);

        public nanoTablesContext(
            AssemblyDefinition assemblyDefinition,
            List<string> explicitTypesOrder,
            ICustomStringSorter stringSorter,
            bool applyAttributesCompression,
            bool verbose,
            bool isCoreLibrary)
        {
            AssemblyDefinition = assemblyDefinition;

            ClassNamesToExclude = new List<string>();
            _verbose = verbose;

            // reset per-context ignored attributes from the immutable defaults
            IgnoringAttributes = new HashSet<string>(s_defaultIgnoringAttributes, StringComparer.Ordinal);

            // add default types to exclude
            SetDefaultTypesToExclude();

            var mainModule = AssemblyDefinition.MainModule;

            // Internal types definitions

            List<TypeDefinition> types = GetOrderedTypes(mainModule, explicitTypesOrder);

            TypeDefinitionTable = new nanoTypeDefinitionTable(types, this);

            // get types to exclude from the types attributes
            ProcessTypesToExclude(types);

            SyncIgnoredAttributesFromAssemblyAttributes(assemblyDefinition.CustomAttributes);
            SyncIgnoredAttributesFromClassNamesToExclude();
            LogClassNamesToExcludeIfVerbose();

            FindPropertyAttributesFromAccessors(types);

            var fields = types
                .SelectMany(item => GetOrderedFields(item.Fields.Where(field => !field.HasConstant)))
                .ToList();
            FieldsTable = new nanoFieldDefinitionTable(fields, this);
            var methods = types.SelectMany(item => GetOrderedMethods(item.Methods)).ToList();

            MethodDefinitionTable = new nanoMethodDefinitionTable(methods, this);

            // native contract (native slots, field layouts and contract hash)
            // computed here so it's available for the 1st pass; recomputed after minimization
            NativeContract = NativeContract.Build(this);

            AttributesTable = new nanoAttributesTable(
                GetAttributes(types, applyAttributesCompression),
                GetAttributes(fields, applyAttributesCompression),
                GetAttributes(methods, applyAttributesCompression),
                this);


            // External references

            AssemblyReferenceTable = new nanoAssemblyReferenceTable(
                mainModule.AssemblyReferences, this);

            var typeReferences = mainModule.GetTypeReferences();

            TypeReferencesTable = new nanoTypeReferenceTable(
                typeReferences, this);

            var typeReferencesNames = new HashSet<string>(
                typeReferences.Select(item => item.FullName),
                StringComparer.Ordinal);

            var memberReferences = mainModule.GetMemberReferences()
                .Where(item =>
                    !item.DeclaringType.IsToExclude() &&
                    !item.DeclaringType.GetElementType().IsToExclude() &&
                    (typeReferencesNames.Contains(item.DeclaringType.FullName) ||
                    item.DeclaringType.GetElementType().IsPrimitive ||
                    item.ContainsGenericParameter ||
                    item.DeclaringType.IsGenericInstance))
                .ToList();

            MemberReferencesTable = new nanoMemberReferencesTable(memberReferences, this);

            FieldReferencesTable = new nanoFieldReferenceTable(
                memberReferences.OfType<FieldReference>(), this);
            MethodReferencesTable = new nanoMethodReferenceTable(
                memberReferences.OfType<MethodReference>(), this);

            // Resources information

            ResourcesTable = new nanoResourcesTable(
                mainModule.Resources, this);
            ResourceDataTable = new nanoResourceDataTable();

            // Strings and signatures

            SignaturesTable = new nanoSignaturesTable(this);
            StringTable = new nanoStringTable(
                this,
                stringSorter);

            // Byte code table
            ByteCodeTable = new nanoByteCodeTable(this);

            // Additional information

            ResourceFileTable = new nanoResourceFileTable(this);

            List<MethodSpecification> methodSpecifications = GetMethodSpecifications(methods);

            MethodSpecificationTable = new nanoMethodSpecificationTable(methodSpecifications, this);

            TypeSpecificationsTable = new nanoTypeSpecificationsTable(this);

            // build list of generic parameters belonging to method defs
            List<GenericParameter> methodDefsGenericParameters = new List<GenericParameter>();

            methodDefsGenericParameters.AddRange(methods.Where(m => m.HasGenericParameters).SelectMany(mm => mm.GenericParameters));

            var generics = types
                            .SelectMany(t => t.GenericParameters)
                            .Concat(methodDefsGenericParameters)
                            .ToList();

            GenericParamsTable = new nanoGenericParamTable(generics, this);

            // Pre-allocate strings from some tables
            AssemblyReferenceTable.AllocateStrings();
            TypeReferencesTable.AllocateStrings();
            foreach (var item in memberReferences)
            {
                StringTable.GetOrCreateStringId(item.Name);

                var fieldReference = item as FieldReference;
                if (fieldReference != null)
                {
                    SignaturesTable.GetOrCreateSignatureId(fieldReference);
                }

                var methodReference = item as MethodReference;
                if (methodReference != null)
                {
                    SignaturesTable.GetOrCreateSignatureId(methodReference);
                }
            }
        }

        /// <summary>
        /// Gets (.NET nanoFramework encoded) method reference identifier (external or internal).
        /// </summary>
        /// <param name="memberReference">Method reference in Mono.Cecil format.</param>
        /// <returns>Reference identifier for passed <paramref name="memberReference"/> value.</returns>
        public ushort GetMethodReferenceId(
            MemberReference memberReference)
        {
            // encodes MethodReference to be decoded with CLR_UncompressMethodToken
            // CLR tables are: 
            // 0: TBL_MethodDef
            // 1: TBL_MethodRef
            // 2: TBL_MemberRef  (TODO find if needed)

            ushort referenceId = 0xFFFF;
            NanoClrTable ownerTable = NanoClrTable.TBL_EndOfAssembly;

            if (memberReference is MethodDefinition)
            {
                // check if method is external
                if (memberReference.DeclaringType.Scope.MetadataScopeType == MetadataScopeType.AssemblyNameReference)
                {
                    // method reference is external
                    ownerTable = NanoClrTable.TBL_MethodRef;
                }
                else
                {
                    // method reference is internal
                    if (MethodDefinitionTable.TryGetMethodReferenceId(memberReference as MethodDefinition, out referenceId))
                    {
                        // method reference is internal => method definition
                        ownerTable = NanoClrTable.TBL_MethodDef;
                    }
                    else
                    {
                        Debug.Fail($"Can't find method definition for {memberReference}");
                    }
                }
            }
            else if (memberReference is MethodReference &&
                 MethodReferencesTable.TryGetMethodReferenceId(memberReference as MethodReference, out referenceId))
            {
                // check if method is external, unless it's a closed generic instance
                if (memberReference.DeclaringType.Scope.MetadataScopeType == MetadataScopeType.AssemblyNameReference
                    && !(memberReference.DeclaringType is GenericInstanceType genericInstanceType
                    && genericInstanceType.HasGenericArguments))
                {
                    // method reference is external
                }
                else
                {
                    // method reference belongs to a TypeSpec

                    // find MethodDef for this 
                    var methodRef = MethodReferencesTable.Items.FirstOrDefault(m => m.DeclaringType.MetadataToken == memberReference.DeclaringType.MetadataToken && m.MetadataToken == memberReference.MetadataToken);

                    if (!MethodReferencesTable.TryGetMethodReferenceId(methodRef, out referenceId))
                    {
                        Debug.Fail($"Can't find MethodRef for {memberReference}");
                    }
                }

                ownerTable = NanoClrTable.TBL_MethodRef;
            }
            else if (memberReference is MethodSpecification &&
                    MethodSpecificationTable.TryGetMethodSpecificationId(memberReference as MethodSpecification, out referenceId))
            {
                // member reference is MethodSpecification
                ownerTable = NanoClrTable.TBL_MethodSpec;
            }
            else
            {
                Debug.Fail($"Can't find any reference for {memberReference}");
            }

            return (ushort)(nanoTokenHelpers.EncodeTableIndex(ownerTable, nanoTokenHelpers.NanoMemberRefTokenTables) | referenceId);
        }

        /// <summary>
        /// Gets (.NET nanoFramework encoded) field reference identifier (external or internal).
        /// </summary>
        /// <param name="fieldReference">Field reference in Mono.Cecil format.</param>
        /// <returns>Reference identifier for passed <paramref name="fieldReference"/> value.</returns>
        public ushort GetFieldReferenceId(
            FieldReference fieldReference)
        {
            // encodes FieldReference to be decoded with CLR_UncompressFieldToken
            // CLR tables are: 
            // 0: TBL_FieldDef
            // 1: TBL_FieldRef

            ushort referenceId;
            NanoClrTable ownerTable = NanoClrTable.TBL_EndOfAssembly;

            if (fieldReference is FieldDefinition)
            {
                // field definition is internal
                if (FieldsTable.TryGetFieldDefinitionId(fieldReference as FieldDefinition, false, out referenceId))
                {
                    // field reference is internal => field definition
                    ownerTable = NanoClrTable.TBL_FieldDef;
                }
                else
                {
                    Debug.Fail($"Can't find field definition for {fieldReference}");
                }
            }
            else if (FieldReferencesTable.TryGetFieldReferenceId(fieldReference, out referenceId))
            {
                // field reference is external
                ownerTable = NanoClrTable.TBL_FieldRef;
            }
            else if (fieldReference is MemberReference)
            {
                // field reference belongs to a TypeSpec
                // find FieldDef for this 
                FieldReference fieldRef = FieldReferencesTable.Items.FirstOrDefault(m => m.DeclaringType.MetadataToken == fieldReference.DeclaringType.MetadataToken && m.Name == fieldReference.Name);

                if (!FieldReferencesTable.TryGetFieldReferenceId(fieldRef, out referenceId))
                {
                    Debug.Fail($"Can't find FieldRef for {fieldReference}");
                }

                // owner is FieldRef
                ownerTable = NanoClrTable.TBL_FieldRef;
            }
            else
            {
                Debug.Fail($"Can't find any reference for {fieldReference}");
            }

            return (ushort)(nanoTokenHelpers.EncodeTableIndex(ownerTable, nanoTokenHelpers.NanoFieldMemberRefTokenTables) | referenceId);
        }

        /// <summary>
        /// Gets metadata token encoded with appropriate prefix.
        /// </summary>
        /// <param name="token">Metadata token in Mono.Cecil format.</param>
        /// <returns>The .NET nanoFramework encoded token for passed <paramref name="token"/> value.</returns>
        public uint GetMetadataToken(
            IMetadataTokenProvider token)
        {
            switch (token.MetadataToken.TokenType)
            {
                case TokenType.TypeRef:
                    TypeReferencesTable.TryGetTypeReferenceId((TypeReference)token, out ushort referenceId);
                    return (uint)0x01000000 | referenceId;
                case TokenType.TypeDef:
                    TypeDefinitionTable.TryGetTypeReferenceId((TypeDefinition)token, out referenceId);
                    return (uint)0x04000000 | referenceId;
                case TokenType.TypeSpec:
                    TypeSpecificationsTable.TryGetTypeReferenceId((TypeReference)token, out referenceId);
                    return (uint)0x09000000 | referenceId;
                case TokenType.Field:
                    FieldsTable.TryGetFieldDefinitionId((FieldDefinition)token, false, out referenceId);
                    return (uint)0x05000000 | referenceId;
                case TokenType.GenericParam:
                    // a bare type parameter is a TypeSpec like in every other instruction
                    if (!TypeSpecificationsTable.TryGetTypeReferenceId((GenericParameter)token, out referenceId))
                    {
                        Debug.Fail("Can't find type specification.");
                        throw new ArgumentException($"Can't find type specification for {token}.");
                    }

                    return (uint)0x09000000 | referenceId;

                default:
                    System.Diagnostics.Debug.Fail("Unsupported TokenType");
                    break;
            }
            return 0U;
        }

        /// <summary>
        /// Gets an (.NET nanoFramework encoded) type reference identifier (all kinds).
        /// </summary>
        /// <param name="typeReference">Type reference in Mono.Cecil format.</param>
        /// <param name="typeReferenceMask">The mask type to add to the encoded type reference Id. TypeRef mask will be added if none is specified.</param>
        /// <returns>Encoded type reference identifier for passed <paramref name="typeReference"/> value.</returns>
        public ushort GetTypeReferenceId(
            TypeReference typeReference)
        {
            // encodes TypeReference to be decoded with CLR_UncompressTypeToken

            NanoClrTable ownerTable = NanoClrTable.TBL_EndOfAssembly;

            if (typeReference is TypeSpecification &&
                TypeSpecificationsTable.TryGetTypeReferenceId(typeReference, out ushort referenceId))
            {
                // is TypeSpec
                ownerTable = NanoClrTable.TBL_TypeSpec;
            }
            else if (typeReference is GenericParameter)
            {
                // is GenericParameter
                if (TypeSpecificationsTable.TryGetTypeReferenceId(typeReference, out referenceId))
                {
                    // found it!
                    ownerTable = NanoClrTable.TBL_TypeSpec;
                }
                else
                {
                    Debug.Fail("Can't find type reference.");
                    throw new ArgumentException($"Can't find type reference for {typeReference}.");
                }
            }
            else if (typeReference is TypeDefinition &&
                     TypeDefinitionTable.TryGetTypeReferenceId(typeReference.Resolve(), out referenceId))
            {
                // is TypeDefinition
                ownerTable = NanoClrTable.TBL_TypeDef;
            }
            else if (TypeReferencesTable.TryGetTypeReferenceId(typeReference, out referenceId))
            {
                // is External type reference
                ownerTable = NanoClrTable.TBL_TypeRef;
            }
            else
            {
                Debug.Fail("Can't find type reference.");
                throw new ArgumentException($"Can't find type reference for {typeReference}.");
            }

            return (ushort)(nanoTokenHelpers.EncodeTableIndex(ownerTable, nanoTokenHelpers.NanoTypeTokenTables) | referenceId);
        }

        private List<MethodSpecification> GetMethodSpecifications(List<MethodDefinition> methods)
        {
            List<MethodSpecification> methodSpecs = new List<MethodSpecification>();

            // need to find MethodSpecs in method body
            foreach (var m in methods.Where(i => i.HasBody))
            {
                foreach (var i in m.Body.Instructions)
                {
                    if (i.Operand is MethodSpecification)
                    {
                        methodSpecs.Add(i.Operand as MethodSpecification);
                    }
                }
            }

            return methodSpecs;
        }

        private List<GenericParameterConstraint> GetGenericParamsConstraints(List<GenericParameter> generics)
        {
            var genericsWithConstraints = generics.Where(g => g.HasConstraints);

            List<GenericParameterConstraint> constraints = new List<GenericParameterConstraint>();

            foreach (var g in genericsWithConstraints)
            {
                constraints.AddRange(g.Constraints);
            }

            return constraints;
        }

        public AssemblyDefinition AssemblyDefinition { get; private set; }

        internal void PrepareStringTable()
        {
            StringTable.BeginCollection();
            StringTable.GetOrCreateAssemblyNameId(AssemblyDefinition.Name.Name);
            foreach (var assembly in AssemblyReferenceTable.Items)
            {
                StringTable.GetOrCreateAssemblyNameId(assembly.Name);
            }

            foreach (var type in TypeReferencesTable.Items)
            {
                StringTable.GetOrCreateStringId(nanoTypeReferenceTable.GetFullName(type));
                StringTable.GetOrCreateStringId(type.Namespace);
            }

            foreach (var type in TypeDefinitionTable.Items)
            {
                StringTable.GetOrCreateStringId(type.Name);
                StringTable.GetOrCreateStringId(type.Namespace);
            }

            foreach (var field in FieldReferencesTable.Items.Cast<FieldReference>().Concat(FieldsTable.Items))
            {
                StringTable.GetOrCreateStringId(field.DeclaringType.Name);
                StringTable.GetOrCreateStringId(field.Name);
            }

            foreach (var method in MethodReferencesTable.Items.Cast<MethodReference>().Concat(MethodDefinitionTable.Items))
            {
                StringTable.GetOrCreateStringId(method.Name);
            }

            foreach (var parameter in GenericParamsTable.Items)
            {
                StringTable.GetOrCreateStringId(parameter.Name);
            }

            foreach (var method in MethodDefinitionTable.Items.Where(m => m.HasBody))
            {
                foreach (var instruction in method.Body.Instructions.Where(i =>
                    i.OpCode.OperandType == Mono.Cecil.Cil.OperandType.InlineString))
                {
                    StringTable.GetOrCreateStringLiteralId((string)instruction.Operand);
                }
            }

            foreach (var attribute in AttributesTable.GetAllAttributes().Select(a => a.Item1))
            {
                foreach (var argument in attribute.ConstructorArguments)
                {
                    CollectAttributeStrings(argument);
                }

                foreach (var argument in attribute.Fields.Concat(attribute.Properties))
                {
                    StringTable.GetOrCreateStringId(argument.Name);
                    CollectAttributeStrings(argument.Argument);
                }
            }

            foreach (var resource in AssemblyDefinition.MainModule.Resources.OfType<EmbeddedResource>())
            {
                StringTable.GetOrCreateStringId(Path.ChangeExtension(resource.Name, ".nanoresources"));
            }
            foreach (var resource in ImportedResourceFiles)
            {
                StringTable.GetOrCreateStringId(resource.Name);
            }

            StringTable.Freeze();
        }

        private void CollectAttributeStrings(CustomAttributeArgument argument)
        {
            if (argument.Value is string text)
            {
                StringTable.GetOrCreateAttributeStringId(text);
            }
            else if (argument.Value is TypeReference type)
            {
                StringTable.GetOrCreateStringId(type.FullName);
            }
            else if (argument.Value is CustomAttributeArgument boxed)
            {
                CollectAttributeStrings(boxed);
            }
            else if (argument.Value is CustomAttributeArgument[] values)
            {
                foreach (var value in values)
                {
                    CollectAttributeStrings(value);
                }
            }
        }

        /// <summary>
        /// Native contract of the assembly: native methods slots, field layouts and contract hash.
        /// </summary>
        public NativeContract NativeContract { get; private set; }

        /// <summary>
        /// Rebuilds the native contract from the current tables (required after minimization).
        /// </summary>
        internal void RebuildNativeContract()
        {
            NativeContract = NativeContract.Build(this);
        }

        public nanoAssemblyReferenceTable AssemblyReferenceTable { get; private set; }

        public nanoTypeReferenceTable TypeReferencesTable { get; private set; }

        public nanoFieldReferenceTable FieldReferencesTable { get; private set; }

        public nanoGenericParamTable GenericParamsTable { get; private set; }

        public nanoMethodSpecificationTable MethodSpecificationTable { get; private set; }

        public nanoMethodReferenceTable MethodReferencesTable { get; private set; }

        public nanoFieldDefinitionTable FieldsTable { get; private set; }

        public nanoMethodDefinitionTable MethodDefinitionTable { get; private set; }

        public nanoTypeDefinitionTable TypeDefinitionTable { get; private set; }

        public nanoMemberReferencesTable MemberReferencesTable { get; private set; }

        public nanoAttributesTable AttributesTable { get; private set; }

        public nanoTypeSpecificationsTable TypeSpecificationsTable { get; private set; }

        public nanoResourcesTable ResourcesTable { get; private set; }

        internal List<nanoResourcesTable.ImportedResourceFile> ImportedResourceFiles { get; } =
            new List<nanoResourcesTable.ImportedResourceFile>();

        public nanoResourceDataTable ResourceDataTable { get; private set; }

        public nanoSignaturesTable SignaturesTable { get; private set; }

        public nanoStringTable StringTable { get; private set; }

        public nanoByteCodeTable ByteCodeTable { get; private set; }

        public nanoResourceFileTable ResourceFileTable { get; private set; }

        public static List<string> ClassNamesToExclude { get; private set; }
        public bool MinimizeComplete { get; internal set; } = false;

        private static void SyncIgnoredAttributesFromAssemblyAttributes(IEnumerable<CustomAttribute> customAttributes)
        {
            foreach (CustomAttribute item in customAttributes)
            {
                // add it to ignore list, if it's not already there
                if ((ClassNamesToExclude.Contains(item.AttributeType.FullName) ||
                     ClassNamesToExclude.Contains(item.AttributeType.DeclaringType?.FullName)) &&
                    !(IgnoringAttributes.Contains(item.AttributeType.FullName) ||
                      IgnoringAttributes.Contains(item.AttributeType.DeclaringType?.FullName)))
                {
                    IgnoringAttributes.Add(item.AttributeType.FullName);
                }
            }
        }

        private static void SyncIgnoredAttributesFromClassNamesToExclude()
        {
            foreach (string className in ClassNamesToExclude)
            {
                if (!IgnoringAttributes.Contains(className))
                {
                    IgnoringAttributes.Add(className);
                }
            }
        }

        private void LogClassNamesToExcludeIfVerbose()
        {
            if (!_verbose)
            {
                return;
            }

            var excludedTypes = new HashSet<string>(StringComparer.Ordinal);

            foreach (string className in ClassNamesToExclude)
            {
                if (string.IsNullOrWhiteSpace(className) ||
                    !excludedTypes.Add(className))
                {
                    continue;
                }

                Console.WriteLine($"Adding '{className}' to collection of classes to exclude");
            }
        }

        /// <summary>
        /// Copies the custom attributes declared on properties onto their get/set accessor methods.
        /// </summary>
        private static void FindPropertyAttributesFromAccessors(IEnumerable<TypeDefinition> types)
        {
            foreach (PropertyDefinition property in types.SelectMany(type => type.Properties).Where(p => p.HasCustomAttributes))
            {
                foreach (MethodDefinition accessor in new[] { property.GetMethod, property.SetMethod })
                {
                    if (accessor == null)
                    {
                        continue;
                    }

                    foreach (CustomAttribute attribute in property.CustomAttributes)
                    {
                        if (!accessor.CustomAttributes.Any(existing => IsSameAttribute(existing, attribute)))
                        {
                            accessor.CustomAttributes.Add(attribute);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Checks if two custom attributes are the same attribute: same constructor and same arguments.
        /// </summary>
        internal static bool IsSameAttribute(CustomAttribute first, CustomAttribute second)
        {
            if (ReferenceEquals(first, second))
            {
                return true;
            }

            if (first.Constructor.MetadataToken != second.Constructor.MetadataToken)
            {
                return false;
            }

            return first.GetBlob().SequenceEqual(second.GetBlob());
        }

        private IEnumerable<Tuple<CustomAttribute, ICustomAttributeProvider>> GetAttributes(
            IEnumerable<ICustomAttributeProvider> types,
            bool applyAttributesCompression)
        {
            if (applyAttributesCompression)
            {
                return types.SelectMany(
                    (item, index) => item.CustomAttributes
                        .Where(attr => !IsAttribute(attr.AttributeType))
                        .OrderByDescending(attr => attr.AttributeType.FullName)
                        .Select(attr => new Tuple<CustomAttribute, ICustomAttributeProvider>(attr, item)));

            }
            return types.SelectMany(
                (item, index) => item.CustomAttributes
                    .Where(attr => !IsAttribute(attr.AttributeType))
                    .Select(attr => new Tuple<CustomAttribute, ICustomAttributeProvider>(attr, item)));
        }

        private bool IsAttribute(
            MemberReference typeReference)
        {
            return
                (IgnoringAttributes.Contains(typeReference.FullName) ||
                 IgnoringAttributes.Contains(typeReference.DeclaringType?.FullName));
        }

        private static List<TypeDefinition> GetOrderedTypes(
            ModuleDefinition mainModule,
            List<string> explicitTypesOrder)
        {
            var unorderedTypes = mainModule.GetTypes()
                .Where(item => item.FullName != "<Module>")
                .ToList();

            if (explicitTypesOrder == null || explicitTypesOrder.Count == 0)
            {
                return SortTypesAccordingUsages(
                    unorderedTypes, mainModule.FileName);
            }

            return explicitTypesOrder
                .Join(unorderedTypes, outer => outer, inner => inner.FullName, (inner, outer) => outer)
                .ToList();
        }

        private static List<TypeDefinition> SortTypesAccordingUsages(
            IEnumerable<TypeDefinition> types,
            string mainModuleName)
        {
            var processedTypes = new HashSet<string>(StringComparer.Ordinal);
            return SortTypesAccordingUsagesImpl(
                types.OrderBy(item => item.FullName),
                mainModuleName, processedTypes)
                .ToList();
        }

        private static IEnumerable<TypeDefinition> SortTypesAccordingUsagesImpl(
            IEnumerable<TypeDefinition> types,
            string mainModuleName,
            ISet<string> processedTypes)
        {
            foreach (var type in types)
            {
                if (processedTypes.Contains(type.FullName))
                {
                    continue;
                }

                if (type.DeclaringType != null)
                {
                    foreach (var declaredIn in SortTypesAccordingUsagesImpl(
                        Enumerable.Repeat(type.DeclaringType, 1), mainModuleName, processedTypes))
                    {
                        yield return declaredIn;
                    }
                }

                foreach (var implement in SortTypesAccordingUsagesImpl(
                    type.Interfaces.Select(itf => itf.InterfaceType.Resolve())
                        .Where(item => item.Module.FileName == mainModuleName),
                    mainModuleName, processedTypes))
                {
                    yield return implement;
                }

                if (processedTypes.Add(type.FullName))
                {
                    var operands = type.Methods
                        .Where(item => item.HasBody)
                        .SelectMany(item => item.Body.Instructions)
                        .Select(item => item.Operand)
                        .OfType<MethodReference>()
                        .ToList();

                    foreach (var fieldType in SortTypesAccordingUsagesImpl(
                        operands.SelectMany(GetTypesList)
                            .Where(item => item.Module.FileName == mainModuleName),
                        mainModuleName, processedTypes))
                    {
                        yield return fieldType;
                    }

                    yield return type;
                }
            }
        }

        private static IEnumerable<TypeDefinition> GetTypesList(
            MethodReference methodReference)
        {
            var returnType = methodReference.ReturnType.Resolve();
            if (returnType != null && returnType.FullName != "System.Void")
            {
                yield return returnType;
            }
            foreach (var parameter in methodReference.Parameters)
            {
                var parameterType = parameter.ParameterType.Resolve();
                if (parameterType != null)
                {
                    yield return parameterType;
                }
            }
        }

        internal static IEnumerable<MethodDefinition> GetOrderedMethods(
            IEnumerable<MethodDefinition> methods)
        {
            var ordered = methods
                .ToList();

            foreach (var method in ordered.Where(item => item.IsVirtual))
            {
                yield return method;
            }

            foreach (var method in ordered.Where(item => !(item.IsVirtual || item.IsStatic)))
            {
                yield return method;
            }

            foreach (var method in ordered.Where(item => item.IsStatic))
            {
                yield return method;
            }
        }

        private static IEnumerable<FieldDefinition> GetOrderedFields(
            IEnumerable<FieldDefinition> fields)
        {
            var ordered = fields
                .ToList();

            foreach (var method in ordered.Where(item => item.IsStatic))
            {
                yield return method;
            }

            foreach (var method in ordered.Where(item => !item.IsStatic))
            {
                yield return method;
            }
        }

        internal void ResetByteCodeTable()
        {
            ByteCodeTable = new nanoByteCodeTable(this);
        }

        internal void ResetSignaturesTable()
        {
            SignaturesTable = new nanoSignaturesTable(this);
        }

        internal void ResetTypeSpecificationsTable()
        {
            TypeSpecificationsTable = new nanoTypeSpecificationsTable(this);
        }

        internal void ResetResourcesTables()
        {
            ResourcesTable = new nanoResourcesTable(
               AssemblyDefinition.MainModule.Resources, this);
            ResourceDataTable = new nanoResourceDataTable();
            ResourceFileTable = new nanoResourceFileTable(this);
        }

        private static void ProcessTypesToExclude(List<TypeDefinition> types)
        {
            // loop through all types and find out which ones have the ExcludeTypeAttribute, so they are added to the exclusion lis
            foreach (TypeDefinition type in types)
            {
                if (type.HasCustomAttributes)
                {
                    CustomAttribute excludeTypeAttribute = type.CustomAttributes.FirstOrDefault(ca => ca.AttributeType.FullName == "System.Runtime.CompilerServices.ExcludeTypeAttribute");
                    if (excludeTypeAttribute != null)
                    {
                        ClassNamesToExclude.Add(type.FullName);
                    }
                }
            }
        }

        private void SetDefaultTypesToExclude()
        {
            ClassNamesToExclude.Add("ThisAssembly");
            ClassNamesToExclude.Add("System.Runtime.CompilerServices.RefSafetyRulesAttribute");
            ClassNamesToExclude.Add("System.Runtime.CompilerServices.AccessedThroughPropertyAttribute");

            // Roslyn compiler-synthesized embedded attribute type (not meaningful at runtime).
            ClassNamesToExclude.Add("Microsoft.CodeAnalysis.EmbeddedAttribute");
        }

    }
}
