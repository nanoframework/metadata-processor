// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Original work from Oleg Rakhmatulin.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using nanoFramework.Tools.MetadataProcessor.Core.Extensions;

namespace nanoFramework.Tools.MetadataProcessor
{
    /// <summary>
    /// Main metadata transformation class - builds .NET nanoFramework assembly
    /// from full .NET Framework assembly metadata represented in Mono.Cecil format.
    /// </summary>
    public sealed class nanoAssemblyBuilder
    {
        private readonly nanoTablesContext _tablesContext;

        private readonly bool _verbose;
        private readonly bool _isCoreLibrary;

        private nanoAssemblyDefinition _lastHeader;

        public nanoTablesContext TablesContext => _tablesContext;

        /// <summary>
        /// Assembly body CRC32 from the most recent final write pass.
        /// </summary>
        public uint LastAssemblyCrc32 => _lastHeader?.LastAssemblyCrc32 ?? 0u;

        /// <summary>
        /// Header CRC32 from the most recent final write pass.
        /// </summary>
        public uint LastHeaderCrc32 => _lastHeader?.LastHeaderCrc32 ?? 0u;

        /// <summary>
        /// Total PE stream size from the most recent final write pass.
        /// </summary>
        public long LastTotalSize => _lastHeader?.LastTotalSize ?? 0L;

        /// <summary>
        /// Header region size hashed for the header CRC32.
        /// </summary>
        public long LastHeaderSize => _lastHeader?.LastHeaderSize ?? 0L;

        /// <summary>
        /// Body region size hashed for the assembly body CRC32.
        /// </summary>
        public long LastBodySize => _lastHeader?.LastBodySize ?? 0L;

        /// <summary>
        /// Native contract hash embedded in the header (nativeMethodsChecksum field).
        /// </summary>
        public uint LastNativeMethodsChecksum => _lastHeader?.LastNativeMethodsChecksum ?? 0u;

        /// <summary>
        /// Assembly version embedded in the header.
        /// </summary>
        public System.Version LastAssemblyVersion => _lastHeader?.LastAssemblyVersion;

        /// <summary>
        /// Creates new instance of <see cref="nanoAssemblyBuilder"/> object.
        /// </summary>
        /// <param name="assemblyDefinition">Original assembly metadata in Mono.Cecil format.</param>
        /// <param name="explicitTypesOrder">List of full type names with explicit ordering.</param>
        /// <param name="stringSorter">Custom string literals sorter for UTs using only.</param>
        /// <param name="applyAttributesCompression">
        /// If contains <c>true</c> each type/method/field should contains one attribute of each type.
        /// </param>
        public nanoAssemblyBuilder(
            AssemblyDefinition assemblyDefinition,
            bool verbose,
            bool isCoreLibrary = false,
            List<string> explicitTypesOrder = null,
            ICustomStringSorter stringSorter = null,
            bool applyAttributesCompression = false)
        {
            _tablesContext = new nanoTablesContext(
                assemblyDefinition,
                explicitTypesOrder,
                stringSorter,
                applyAttributesCompression,
                verbose,
                isCoreLibrary);

            _verbose = verbose;
            _isCoreLibrary = isCoreLibrary;
        }

        /// <summary>
        /// Writes all .NET nanoFramework metadata into output stream.
        /// </summary>
        /// <param name="binaryWriter">Binary writer with correct endianness.</param>
        public void Write(
            nanoBinaryWriter binaryWriter)
        {
            var header = new nanoAssemblyDefinition(
                _tablesContext,
                _isCoreLibrary);
            header.Write(binaryWriter, true);

            foreach (InanoTable table in GetTables(_tablesContext))
            {
                long tableBegin = (binaryWriter.BaseStream.Position + 3) & 0xFFFFFFFC;
                table.Write(binaryWriter);

                long padding = (4 - ((binaryWriter.BaseStream.Position - tableBegin) % 4)) % 4;
                binaryWriter.WriteBytes(new byte[padding]);

                header.UpdateTableOffset(binaryWriter, tableBegin, padding);
            }

            binaryWriter.BaseStream.Seek(0, SeekOrigin.Begin);
            header.Write(binaryWriter, false);

            _lastHeader = header;
        }

        /// <summary>
        /// Minimizes the assembly, removing unwanted and unused elements.
        /// </summary>
        /// <remarks>
        /// In order to minimize an assembly it has to have been previously compiled.
        /// </remarks>
        public void Minimize()
        {
            // remove unused types

            // build collection with all types except the ones to exclude
            HashSet<MetadataToken> setNew = new HashSet<MetadataToken>();
            HashSet<MetadataToken> set = new HashSet<MetadataToken>();

            foreach (TypeDefinition t in _tablesContext.TypeDefinitionTable.Items)
            {
                if (!t.IsToExclude())
                {
                    setNew.Add(t.MetadataToken);
                }
                else
                {
                    if (_verbose)
                    {
                        Console.WriteLine($"Excluding {t.FullName}");
                    }
                }
            }

            while (setNew.Count > 0)
            {
                HashSet<MetadataToken> setAdd = new HashSet<MetadataToken>();

                foreach (MetadataToken t in setNew.OrderBy(t => t.ToInt32()))
                {
                    set.Add(t);

                    if (_verbose)
                    {
                        string typeDescription = TokenToString(t);
                        Console.WriteLine($"Including {typeDescription}");
                    }

                    HashSet<MetadataToken> setTmp;

                    try
                    {
                        setTmp = BuildDependencyList(t);
                    }
                    catch (Exception)
                    {
                        Console.WriteLine($"Exception processing token {t.ToInt32().ToString("x8")} {TokenToString(t)}");
                        throw;
                    }

                    // show dependencies
                    if (_verbose)
                    {
                        ShowDependencies(t, set, setTmp);
                    }

                    // copy type def
                    foreach (MetadataToken td in setTmp.OrderBy(mt => mt.ToInt32()))
                    {
                        setAdd.Add(td);
                    }
                }

                // remove type
                setNew = new HashSet<MetadataToken>();

                foreach (MetadataToken t in setAdd.OrderBy(mt => mt.ToInt32()))
                {
                    if (!set.Contains(t))
                    {
                        setNew.Add(t);
                    }
                }
            }

            // need to reset several tables so they are recreated only with the used items
            // order matters on several cases because the list recreation populates others
            _tablesContext.ResetByteCodeTable();
            _tablesContext.ResetSignaturesTable();
            _tablesContext.ResetResourcesTables();
            _tablesContext.AssemblyReferenceTable.RemoveUnusedItems(set);
            _tablesContext.TypeReferencesTable.RemoveUnusedItems(set);
            _tablesContext.FieldsTable.RemoveUnusedItems(set);
            _tablesContext.GenericParamsTable.RemoveUnusedItems(set);
            _tablesContext.MethodSpecificationTable.RemoveUnusedItems(set);
            _tablesContext.FieldReferencesTable.RemoveUnusedItems(set);
            _tablesContext.MethodDefinitionTable.RemoveUnusedItems(set);
            _tablesContext.MethodReferencesTable.RemoveUnusedItems(set);
            _tablesContext.TypeDefinitionTable.RemoveUnusedItems(set);
            _tablesContext.TypeDefinitionTable.ResetByteCodeOffsets();
            _tablesContext.ResetTypeSpecificationsTable();
            _tablesContext.AttributesTable.RemoveUnusedItems(set);

            // renormalise type definitions look-up tables
            // by removing items that are not used

            foreach (TypeDefinition c in _tablesContext.TypeDefinitionTable.Items)
            {
                // collect fields to remove
                List<FieldDefinition> fieldsToRemove = new List<FieldDefinition>();

                foreach (FieldDefinition f in c.Fields)
                {
                    if (_tablesContext.FieldsTable.Items.FirstOrDefault(i => i.MetadataToken == f.MetadataToken) == null)
                    {
                        fieldsToRemove.Add(f);
                    }
                }

                // remove unused fields
                fieldsToRemove.Select(i => c.Fields.Remove(i)).ToList();

                // collect methods to remove
                List<MethodDefinition> methodsToRemove = new List<MethodDefinition>();

                foreach (MethodDefinition m in c.Methods)
                {
                    if (_tablesContext.MethodDefinitionTable.Items.FirstOrDefault(i => i.MetadataToken == m.MetadataToken) == null)
                    {
                        methodsToRemove.Add(m);
                    }
                }

                // remove unused methods
                methodsToRemove.Select(i => c.Methods.Remove(i)).ToList();

                // collect interfaces to remove
                List<InterfaceImplementation> interfacesToRemove = new List<InterfaceImplementation>();

                foreach (InterfaceImplementation i in c.Interfaces)
                {
                    // remove unused interfaces
                    bool used = false;

                    // because we don't have an interface definition table
                    // have to do it the hard way: search the type definition that contains the interface type
                    foreach (TypeDefinition t in _tablesContext.TypeDefinitionTable.Items)
                    {
                        InterfaceImplementation ii1 = t.Interfaces.FirstOrDefault(ii => ii.MetadataToken == i.MetadataToken);
                        if (ii1 != null)
                        {
                            used = true;

                            break;
                        }
                    }

                    if (!used)
                    {
                        interfacesToRemove.Add(i);
                    }
                }

                interfacesToRemove.Select(i => c.Interfaces.Remove(i)).ToList();
            }

            _tablesContext.TypeSpecificationsTable.RemoveEmptyItems();

            // native contract has to be rebuilt with the minimized tables
            _tablesContext.RebuildNativeContract();

            // flag minimize completed
            _tablesContext.MinimizeComplete = true;

            _tablesContext.PrepareStringTable();
        }

        private void ShowDependencies(MetadataToken token, HashSet<MetadataToken> set, HashSet<MetadataToken> setTmp)
        {
            string tokenFrom = TokenToString(token);

            foreach (MetadataToken m in setTmp.OrderBy(mt => mt.ToInt32()))
            {
                if (!set.Contains(m))
                {
                    try
                    {
                        Console.WriteLine($"{tokenFrom} -> {TokenToString(m)}");
                    }
                    catch (Exception)
                    {
                        throw new ArgumentException($"Exception listing token dependencies. Problematic token is 0x{m.ToInt32().ToString("x8")}.");
                    }
                }
            }
        }

        /// <summary>
        /// Returns the native contract hash of the assembly.
        /// </summary>
        /// <returns>Native contract hash of the assembly.</returns>
        /// <remarks>
        /// Need to call <see cref="Minimize()"/> before calling this method otherwise the native contract hash is not available.
        /// </remarks>
        public string GetNativeContractHash()
        {
            if (_tablesContext.MinimizeComplete)
            {
                return $"0x{_tablesContext.NativeContract.Hash.ToString("X8")}";
            }
            else
            {
                throw new InvalidOperationException("Error: can't provide checksum without compiling the assembly first.");
            }
        }

        private void ShowDependencies(int token, HashSet<int> set, HashSet<int> setTmp)
        {
            string tokenFrom = TokenToString(token);

            foreach (int m in setTmp.OrderBy(mt => mt))
            {
                if (!set.Contains(m))
                {
                    System.Console.WriteLine($"{tokenFrom} -> {TokenToString(m)}");
                }
            }
        }
        private void AddAttributeEnumTypes(CustomAttribute attribute, HashSet<MetadataToken> set)
        {
            foreach (CustomAttributeArgument argument in attribute.ConstructorArguments)
            {
                AddAttributeEnumTypes(argument, set);
            }

            foreach (CustomAttributeNamedArgument named in attribute.Fields.Concat(attribute.Properties))
            {
                AddAttributeEnumTypes(named.Argument, set);
            }
        }

        private void AddAttributeEnumTypes(CustomAttributeArgument argument, HashSet<MetadataToken> set)
        {
            if (argument.Value is CustomAttributeArgument[] items)
            {
                foreach (CustomAttributeArgument item in items)
                {
                    AddAttributeEnumTypes(item, set);
                }
            }
            else if (argument.Value is CustomAttributeArgument nested)
            {
                AddAttributeEnumTypes(nested, set);
            }
            else if (!argument.Type.IsArray)
            {
                TypeDefinition enumType = argument.Type.Resolve();

                if (enumType?.IsEnum == true)
                {
                    // the argument type is decoded from the blob by name, so it may not be the table's own instance
                    TypeReference reference = _tablesContext.TypeReferencesTable.FindEnumReference(argument.Type, enumType);

                    if (reference != null)
                    {
                        set.Add(reference.MetadataToken);
                    }

                    if (enumType.Module == _tablesContext.AssemblyDefinition.MainModule)
                    {
                        set.Add(enumType.MetadataToken);
                    }
                }
            }
        }

        private HashSet<int> BuildDependencyList(int token)
        {
            HashSet<MetadataToken> tokens = BuildDependencyList(_tablesContext.AssemblyDefinition.MainModule.LookupToken(token).MetadataToken);

            var output = new HashSet<int>();

            var dummy = tokens.Select(t => output.Add(t.ToInt32())).ToList();

            return output;
        }

        private HashSet<MetadataToken> BuildDependencyList(MetadataToken token)
        {
            HashSet<MetadataToken> set = new HashSet<MetadataToken>();

            switch (token.TokenType)
            {
                case TokenType.TypeRef:
                    // object, string and the primitive types read from a signature have no row
                    if (token.RID == 0)
                    {
                        break;
                    }

                    TypeReference tr = _tablesContext.TypeReferencesTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (tr.IsNested)
                    {
                        set.Add(tr.DeclaringType.MetadataToken);
                    }
                    else
                    {
                        switch (tr.Scope.MetadataToken.TokenType)
                        {
                            case TokenType.AssemblyRef:
                            case TokenType.TypeRef:
                                set.Add(tr.Scope.MetadataToken);
                                break;
                        }
                    }
                    break;

                case TokenType.MemberRef:

                    FieldReference fr = null;

                    // try to find a method reference
                    MethodReference mr = _tablesContext.MethodReferencesTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (mr != null &&
                        mr.ReturnType != null)
                    {
                        // keep the MemberRef itself
                        set.Add(token);

                        if (mr.DeclaringType != null)
                        {
                            if (mr.DeclaringType is TypeSpecification)
                            {
                                // Cecil.Mono has a bug providing TypeSpecs Metadata tokens generic parameters variables, so we need to check against our internal table and build one from it
                                if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(mr.DeclaringType, out ushort referenceId))
                                {
                                    // add "fabricated" token for TypeSpec using the referenceId as RID
                                    set.Add(new MetadataToken(
                                        TokenType.TypeSpec,
                                        referenceId));
                                }
                                else
                                {
                                    // TypeSpec not in the table - two benign scenarios:
                                    // 1. RID == 0: open generic synthesised by Mono.Cecil inside a generic method body
                                    //    (e.g. Pair<!0,!1> inside PairCollection<TKey,TValue>); encoded inline, never a table row.
                                    // 2. Added only to _idByTypeSpecifications (not _indexByTypeReference) by
                                    //    FillTypeSpecsFromMemberReferences - TryGetTypeReferenceId cannot find it.
                                    // In both cases the element-type token below is sufficient; the TypeSpec
                                    // table is rebuilt fresh by ResetTypeSpecificationsTable().
                                }

                                // add the metadata token for the element type
                                set.Add(mr.DeclaringType.GetElementType().MetadataToken);
                                PinTypeSpecificationParts(mr.DeclaringType, set);
                            }
                            else
                            {
                                set.Add(mr.DeclaringType.MetadataToken);
                            }
                        }

                        // return type modifiers - handle modifiers properly
                        TypeReference mrReturnType = mr.ReturnType;

                        // Unwrap any modifiers and add them to dependencies
                        while (mrReturnType is RequiredModifierType mrReqMod)
                        {
                            set.Add(mrReqMod.ModifierType.MetadataToken);
                            mrReturnType = mrReqMod.ElementType;
                        }

                        while (mrReturnType is OptionalModifierType mrOptMod)
                        {
                            set.Add(mrOptMod.ModifierType.MetadataToken);
                            mrReturnType = mrOptMod.ElementType;
                        }

                        // Handle by-reference types
                        if (mrReturnType is ByReferenceType mrByRef)
                        {
                            mrReturnType = mrByRef.ElementType;

                            // Check again for modifiers inside the by-reference
                            while (mrReturnType is RequiredModifierType mrReqMod2)
                            {
                                set.Add(mrReqMod2.ModifierType.MetadataToken);
                                mrReturnType = mrReqMod2.ElementType;
                            }

                            while (mrReturnType is OptionalModifierType mrOptMod2)
                            {
                                set.Add(mrOptMod2.ModifierType.MetadataToken);
                                mrReturnType = mrOptMod2.ElementType;
                            }
                        }

                        PinTypeSpecificationParts(mrReturnType, set, pinTypeSpecs: true);

                        // Now process the actual return type
                        if (mrReturnType.IsValueType &&
                            !mrReturnType.IsPrimitive)
                        {
                            set.Add(mrReturnType.MetadataToken);
                        }
                        else if (mrReturnType.IsArray)
                        {
                            if (mrReturnType.DeclaringType != null)
                            {
                                set.Add(mrReturnType.DeclaringType.MetadataToken);
                            }
                            else
                            {
                                if (mrReturnType.GetElementType().FullName != "System.Void" &&
                                    mrReturnType.GetElementType().FullName != "System.String" &&
                                    mrReturnType.GetElementType().FullName != "System.Object" &&
                                    !mrReturnType.GetElementType().IsPrimitive)
                                {
                                    set.Add(mrReturnType.GetElementType().MetadataToken);
                                }
                            }
                        }
                        else
                        {
                            if (mrReturnType.MetadataType == MetadataType.ValueType)
                            {
                                if (mrReturnType.FullName != "System.Void" &&
                                    mrReturnType.FullName != "System.String" &&
                                    mrReturnType.FullName != "System.Object" &&
                                    !mrReturnType.IsPrimitive)
                                {
                                    set.Add(mrReturnType.MetadataToken);
                                }
                            }
                            if (mrReturnType.MetadataType == MetadataType.Class)
                            {
                                set.Add(mrReturnType.MetadataToken);
                            }
                        }

                        // parameters
                        foreach (ParameterDefinition p in mr.Parameters)
                        {
                            PinTypeSpecificationParts(p.ParameterType, set, pinTypeSpecs: true);

                            if (p.ParameterType.DeclaringType != null)
                            {
                                TypeDefinition resolvedType = p.ParameterType.Resolve();
                                if (resolvedType != null && resolvedType.IsEnum)
                                {
                                    set.Add(p.ParameterType.MetadataToken);
                                }
                                else
                                {
                                    set.Add(p.ParameterType.DeclaringType.MetadataToken);
                                }
                            }
                            if (p.ParameterType.MetadataType == MetadataType.Class)
                            {
                                set.Add(p.ParameterType.MetadataToken);
                            }
                            if (p.ParameterType.IsValueType &&
                                !p.ParameterType.IsPrimitive)
                            {
                                set.Add(p.ParameterType.MetadataToken);
                            }
                            if (p.ParameterType is GenericInstanceType)
                            {
                                set.Add(p.ParameterType.MetadataToken);
                                set.Add(p.ParameterType.GetElementType().MetadataToken);
                            }
                        }
                    }

                    if (mr == null)
                    {
                        // try now with field references
                        fr = _tablesContext.FieldReferencesTable.Items
                                 .FirstOrDefault(i => i.MetadataToken == token);

                        if (fr != null)
                        {
                            // keep the MemberRef itself
                            set.Add(token);

                            if (fr.DeclaringType != null)
                            {
                                if (fr.DeclaringType is TypeSpecification)
                                {
                                    // Cecil.Mono has a bug providing TypeSpecs Metadata tokens generic parameters variables, so we need to check against our internal table and build one from it
                                    if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(fr.DeclaringType, out ushort referenceId))
                                    {
                                        // add "fabricated" token for TypeSpec using the referenceId as RID
                                        set.Add(new MetadataToken(
                                            TokenType.TypeSpec,
                                            referenceId));
                                    }
                                    else
                                    {
                                        // TypeSpec not in the table - two benign scenarios:
                                        // 1. RID == 0: open generic synthesised by Mono.Cecil inside a generic method body.
                                        // 2. Added only to _idByTypeSpecifications (not _indexByTypeReference) by
                                        //    FillTypeSpecsFromMemberReferences - TryGetTypeReferenceId cannot find it.
                                        // The element-type token below is sufficient; TypeSpec table is rebuilt fresh.
                                    }

                                    // add the metadata token for the element type
                                    set.Add(fr.DeclaringType.GetElementType().MetadataToken);
                                    PinTypeSpecificationParts(fr.DeclaringType, set);
                                }
                                else
                                {
                                    set.Add(fr.DeclaringType.MetadataToken);
                                }
                            }

                            PinTypeSpecificationParts(fr.FieldType, set, pinTypeSpecs: true);

                            if (fr.FieldType.MetadataType == MetadataType.Class)
                            {
                                set.Add(fr.FieldType.MetadataToken);
                            }
                            else if (!fr.FieldType.IsPrimitive &&
                                      fr.FieldType.IsValueType &&
                                      fr.FieldType.FullName != "System.Void" &&
                                      fr.FieldType.FullName != "System.String" &&
                                      fr.FieldType.FullName != "System.Object")
                            {
                                set.Add(fr.FieldType.MetadataToken);
                            }
                            else if (fr.FieldType.IsArray)
                            {
                                if (fr.FieldType.DeclaringType != null)
                                {
                                    set.Add(fr.FieldType.DeclaringType.MetadataToken);
                                }
                                else
                                {
                                    TypeReference elementType = fr.FieldType.GetElementType();

                                    if (elementType.FullName != "System.Void" &&
                                         elementType.FullName != "System.String" &&
                                         elementType.FullName != "System.Object" &&
                                        !elementType.IsPrimitive)
                                    {
                                        set.Add(elementType.MetadataToken);
                                    }
                                }
                            }
                            else if (fr.FieldType.DeclaringType != null)
                            {
                                set.Add(fr.FieldType.DeclaringType.MetadataToken);
                            }
                        }
                    }

                    Debug.Assert(mr != null || fr != null);

                    break;

                case TokenType.TypeSpec:
                    // Developer notes:
                    // Because the issue with Mono.Cecil not providing the correct metadata token for TypeSpec,
                    // need to search the TypeSpec token in the two "formats".
                    // 1. The original token as provided by Mono.Cecil
                    // 2. The "fabricated" token, which is the one that is used in the TypeSpec table
                    // It's OK to add both to the set because they end up referencing to the same type.
                    // Anyways, as this a minimize operation, it's preferable to have both rather than none.

                    // start searching for metadata token
                    TypeReference ts1 = _tablesContext.TypeSpecificationsTable.TryGetTypeSpecification(token);

                    if (ts1 != null)
                    {
                        // found it, let's add it
                        set.Add(token);
                    }

                    // now try to find the TypeSpec from the "fabricated" token, using the RID 
                    TypeReference ts2 = _tablesContext.TypeSpecificationsTable.TryGetTypeReferenceByIndex((ushort)token.RID);

                    if (ts2 != null)
                    {
                        set.Add(ts2.MetadataToken);
                    }

                    // sanity check
                    Debug.Assert(ts1 != null || ts2 != null);

                    break;

                case TokenType.TypeDef:
                    TypeDefinition td = _tablesContext.TypeDefinitionTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (td.BaseType != null)
                    {
                        PinSupertype(td.BaseType, set);
                    }

                    if (td.DeclaringType != null)
                    {
                        set.Add(td.DeclaringType.MetadataToken);
                    }

                    // include attributes
                    foreach (CustomAttribute c in td.CustomAttributes)
                    {
                        if (!nanoTablesContext.ClassNamesToExclude.Contains(c.AttributeType.FullName) &&
                            c.AttributeType.IsToInclude())
                        {
                            set.Add(c.Constructor.MetadataToken);
                            AddAttributeEnumTypes(c, set);
                        }
                    }

                    // fields
                    IEnumerable<FieldDefinition> tdFields = td.Fields.Where(f => !f.IsLiteral);

                    foreach (FieldDefinition f in tdFields)
                    {
                        if (!nanoTablesContext.ClassNamesToExclude.Contains(f.DeclaringType.FullName))
                        {
                            set.Add(f.MetadataToken);
                        }
                    }

                    // generic parameters
                    foreach (GenericParameter g in td.GenericParameters)
                    {
                        if (!nanoTablesContext.ClassNamesToExclude.Contains(g.DeclaringType.FullName))
                        {
                            set.Add(g.MetadataToken);
                        }
                    }

                    // methods
                    foreach (MethodDefinition m in td.Methods)
                    {
                        if (!nanoTablesContext.ClassNamesToExclude.Contains(m.DeclaringType.FullName))
                        {
                            set.Add(m.MetadataToken);
                        }
                    }

                    // interfaces
                    foreach (InterfaceImplementation i in td.Interfaces)
                    {
                        if (!nanoTablesContext.ClassNamesToExclude.Contains(i.InterfaceType.FullName))
                        {
                            set.Add(i.MetadataToken);
                        }
                    }

                    break;

                case TokenType.Field:
                    FieldDefinition fd = _tablesContext.FieldsTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    PinTypeSpecificationParts(fd.FieldType, set, pinTypeSpecs: true);

                    if (fd.FieldType is GenericInstanceType)
                    {
                        set.Add(fd.FieldType.MetadataToken);
                        set.Add(fd.FieldType.GetElementType().MetadataToken);
                    }
                    else if (fd.FieldType.IsValueType &&
                             !fd.FieldType.IsPrimitive)
                    {
                        set.Add(fd.FieldType.MetadataToken);
                    }
                    else if (fd.FieldType.IsArray)
                    {
                        if (fd.FieldType.DeclaringType != null)
                        {
                            set.Add(fd.FieldType.DeclaringType.MetadataToken);
                        }
                        else
                        {
                            if (fd.FieldType.GetElementType().FullName != "System.Void" &&
                                fd.FieldType.GetElementType().FullName != "System.String" &&
                                fd.FieldType.GetElementType().FullName != "System.Object" &&
                                !fd.FieldType.GetElementType().IsPrimitive)
                            {
                                set.Add(fd.FieldType.GetElementType().MetadataToken);
                            }
                        }
                    }
                    else if (!fd.FieldType.IsValueType &&
                             !fd.FieldType.IsPrimitive &&
                              fd.FieldType.FullName != "System.Void" &&
                              fd.FieldType.FullName != "System.String" &&
                              fd.FieldType.FullName != "System.Object")
                    {
                        set.Add(fd.FieldType.MetadataToken);
                    }

                    // attributes
                    foreach (CustomAttribute c in fd.CustomAttributes)
                    {
                        if (!nanoTablesContext.ClassNamesToExclude.Contains(c.AttributeType.FullName) &&
                            c.AttributeType.IsToInclude())
                        {
                            set.Add(c.Constructor.MetadataToken);
                            AddAttributeEnumTypes(c, set);
                        }
                    }

                    break;

                case TokenType.Method:
                    MethodDefinition md = _tablesContext.MethodDefinitionTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    // return value - handle modifiers properly
                    TypeReference mdReturnType = md.ReturnType;

                    // Unwrap any modifiers and add them to dependencies
                    while (mdReturnType is RequiredModifierType mdReqMod)
                    {
                        set.Add(mdReqMod.ModifierType.MetadataToken);
                        mdReturnType = mdReqMod.ElementType;
                    }

                    while (mdReturnType is OptionalModifierType mdOptMod)
                    {
                        set.Add(mdOptMod.ModifierType.MetadataToken);
                        mdReturnType = mdOptMod.ElementType;
                    }

                    // Handle by-reference types
                    if (mdReturnType is ByReferenceType mdByRef)
                    {
                        mdReturnType = mdByRef.ElementType;

                        // Check again for modifiers inside the by-reference
                        while (mdReturnType is RequiredModifierType mdReqMod2)
                        {
                            set.Add(mdReqMod2.ModifierType.MetadataToken);
                            mdReturnType = mdReqMod2.ElementType;
                        }

                        while (mdReturnType is OptionalModifierType mdOptMod2)
                        {
                            set.Add(mdOptMod2.ModifierType.MetadataToken);
                            mdReturnType = mdOptMod2.ElementType;
                        }
                    }

                    PinTypeSpecificationParts(mdReturnType, set, pinTypeSpecs: true);

                    // Now process the actual return type
                    if (mdReturnType.IsValueType
                  && !mdReturnType.IsPrimitive)
                    {
                        set.Add(mdReturnType.MetadataToken);
                    }
                    else if (mdReturnType.IsArray)
                    {
                        if (mdReturnType.DeclaringType != null)
                        {
                            set.Add(mdReturnType.DeclaringType.MetadataToken);
                        }
                        else
                        {
                            if (mdReturnType.GetElementType().FullName != "System.Void" &&
                                      mdReturnType.GetElementType().FullName != "System.String" &&
                           mdReturnType.GetElementType().FullName != "System.Object" &&
                           !mdReturnType.GetElementType().IsPrimitive)
                            {
                                set.Add(mdReturnType.GetElementType().MetadataToken);
                            }
                        }
                    }
                    else if (!mdReturnType.IsValueType &&
                           !mdReturnType.IsPrimitive &&
               mdReturnType.FullName != "System.Void" &&
                     mdReturnType.FullName != "System.String" &&
                 mdReturnType.FullName != "System.Object")
                    {
                        set.Add(mdReturnType.MetadataToken);
                    }

                    // generic parameters
                    if (md.HasGenericParameters)
                    {
                        foreach (GenericParameter gp in md.GenericParameters)
                        {
                            set.Add(gp.MetadataToken);
                        }
                    }

                    // parameters
                    foreach (ParameterDefinition p in md.Parameters)
                    {
                        PinTypeSpecificationParts(p.ParameterType, set, pinTypeSpecs: true);

                        TypeReference parameterType = null;

                        if (p.ParameterType is ByReferenceType byReference)
                        {
                            parameterType = byReference.ElementType;
                        }
                        else
                        {
                            parameterType = p.ParameterType;
                        }

                        if (parameterType.IsArray)
                        {
                            if (parameterType.DeclaringType != null)
                            {
                                set.Add(parameterType.DeclaringType.MetadataToken);
                            }
                            else
                            {
                                if (parameterType.GetElementType().FullName != "System.Void"
                                    && parameterType.GetElementType().FullName != "System.String"
                                    && parameterType.GetElementType().FullName != "System.Object"
                                    && !parameterType.GetElementType().IsPrimitive)
                                {
                                    set.Add(parameterType.GetElementType().MetadataToken);
                                }
                            }
                        }
                        else if (parameterType.MetadataType == MetadataType.Class)
                        {
                            set.Add(parameterType.MetadataToken);
                        }
                        else if (parameterType is GenericInstanceType)
                        {
                            // Cecil.Mono has a bug providing TypeSpecs Metadata tokens generic parameters variables, so we need to check against our internal table and build one from it
                            if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(parameterType, out ushort referenceId))
                            {
                                // add "fabricated" token for TypeSpec using the referenceId as RID
                                set.Add(new MetadataToken(
                                    TokenType.TypeSpec,
                                    referenceId));
                            }

                            // add the metadata token for the element type
                            set.Add(parameterType.GetElementType().MetadataToken);
                        }
                        else if (parameterType.IsValueType &&
                                 !parameterType.IsPrimitive)
                        {
                            set.Add(parameterType.MetadataToken);
                        }
                        else if (parameterType is GenericParameter)
                        {
                            set.Add(parameterType.MetadataToken);

                            foreach (GenericParameter gp in parameterType.GenericParameters)
                            {
                                set.Add(gp.MetadataToken);
                                if (parameterType.DeclaringType != null)
                                {
                                    set.Add(parameterType.DeclaringType.MetadataToken);
                                }
                            }

                            if (parameterType.DeclaringType != null)
                            {
                                set.Add(parameterType.DeclaringType.MetadataToken);
                            }
                        }
                        else if (!parameterType.IsValueType
                                 && !parameterType.IsPrimitive
                                 && parameterType.FullName != "System.Void"
                                 && parameterType.FullName != "System.String"
                                 && parameterType.FullName != "System.Object")
                        {
                            set.Add(parameterType.MetadataToken);
                        }
                    }

                    if (md.HasBody)
                    {
                        // variables
                        foreach (VariableDefinition v in md.Body.Variables)
                        {
                            PinTypeSpecificationParts(v.VariableType, set, pinTypeSpecs: true);

                            if (v.VariableType.DeclaringType != null)
                            {
                                TypeDefinition resolvedType = v.VariableType.Resolve();

                                if (resolvedType != null && resolvedType.IsEnum)
                                {
                                    set.Add(v.VariableType.MetadataToken);
                                }
                                else
                                {
                                    set.Add(v.VariableType.DeclaringType.MetadataToken);
                                }
                            }
                            else if (v.VariableType.MetadataType == MetadataType.Class)
                            {
                                set.Add(v.VariableType.MetadataToken);
                            }
                            else if (v.VariableType.MetadataType == MetadataType.Array)
                            {
                                if (v.VariableType.GetElementType().FullName != "System.Void"
                                    && v.VariableType.GetElementType().FullName != "System.String"
                                    && v.VariableType.GetElementType().FullName != "System.Object"
                                    && !v.VariableType.GetElementType().IsPrimitive)
                                {
                                    set.Add(v.VariableType.GetElementType().MetadataToken);
                                }
                            }
                            else if (v.VariableType is GenericInstanceType)
                            {
                                // Cecil.Mono has a bug providing TypeSpecs Metadata tokens generic parameters variables, so we need to check against our internal table and build one from it
                                if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(v.VariableType, out ushort referenceId))
                                {
                                    // add "fabricated" token for TypeSpec using the referenceId as RID
                                    set.Add(new MetadataToken(
                                        TokenType.TypeSpec,
                                        referenceId));
                                }

                                // add the metadata token for the element type
                                set.Add(v.VariableType.GetElementType().MetadataToken);
                            }
                            else if (v.VariableType.IsValueType
                                     && !v.VariableType.IsPrimitive)
                            {
                                set.Add(v.VariableType.MetadataToken);
                            }
                            else if (v.VariableType.IsPointer)
                            {
                                string message = $"Pointer types in unsafe code aren't supported. Can't use {v.VariableType} variable in \"{md.FullName}\".";

                                Console.WriteLine(message);
                                throw new Exception(message);
                            }
                        }

                        // op codes
                        foreach (Instruction i in md.Body.Instructions)
                        {
                            if (i.Operand is GenericInstanceMethod genericInstanceMethod)
                            {
                                // add the MethodSpec token for this instantiation
                                if (_tablesContext.MethodSpecificationTable.TryGetMethodSpecificationId(
                                    genericInstanceMethod,
                                    out ushort methodSpecId))
                                {
                                    set.Add(genericInstanceMethod.MetadataToken);
                                }

                                // also keep the underlying generic‐method definition
                                set.Add(genericInstanceMethod.ElementMethod.MetadataToken);

                                // if the declaring type is itself a TypeSpec, add it too
                                // Cecil.Mono has a bug providing TypeSpecs Metadata tokens generic parameters variables, so we need to check against our internal table and build one from it
                                if (genericInstanceMethod.DeclaringType is TypeSpecification ts
                                    && _tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(ts, out ushort typeSpecId))
                                {
                                    // add "fabricated" token for TypeSpec using the referenceId as RID
                                    set.Add(new MetadataToken(TokenType.TypeSpec, typeSpecId));

                                    // add the metadata token for the element type
                                    set.Add(ts.GetElementType().MetadataToken);
                                }

                                // capture the *return‐type* of the instantiation (e.g. T[] for Array.Empty<T>())
                                TypeReference returnType = genericInstanceMethod.ReturnType;
                                if (returnType is ArrayType arrayType)
                                {
                                    // Cecil.Mono has a bug providing TypeSpecs Metadata tokens generic parameters variables, so we need to check against our internal table and build one from it
                                    if (_tablesContext.TypeSpecificationsTable
                                            .TryGetTypeReferenceId(arrayType.GetElementType(), out ushort arraySpecId))
                                    {
                                        // add "fabricated" token for TypeSpec using the referenceId as RID
                                        set.Add(new MetadataToken(TokenType.TypeSpec, arraySpecId));
                                    }
                                    else
                                    {
                                        Debug.Fail($"Missing Array TypeSpec for {arrayType}");
                                    }

                                    set.Add(arrayType.GetElementType().MetadataToken);

                                    // still pin the element T itself
                                    TypeReference elementType = arrayType.GetElementType();
                                    if (elementType.FullName != "System.Void" && !elementType.IsPrimitive)
                                    {
                                        set.Add(elementType.MetadataToken);
                                    }
                                }
                                else if (returnType is GenericInstanceType genericInstanceType)
                                {
                                    set.Add(genericInstanceType.MetadataToken);
                                    set.Add(genericInstanceType.ElementType.MetadataToken);
                                }
                                else if (returnType.MetadataType == MetadataType.Class
                                    || (returnType.IsValueType && !returnType.IsPrimitive))
                                {
                                    set.Add(returnType.MetadataToken);
                                }

                                // capture any *parameter* types
                                foreach (ParameterDefinition p in genericInstanceMethod.Parameters)
                                {
                                    TypeReference parameterType = p.ParameterType;

                                    if (parameterType is ArrayType at)
                                    {
                                        // Cecil.Mono has a bug providing TypeSpecs Metadata tokens generic parameters variables, so we need to check against our internal table and build one from it
                                        if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(at, out ushort atSpecId))
                                        {
                                            // add "fabricated" token for TypeSpec using the referenceId as RID
                                            set.Add(new MetadataToken(TokenType.TypeSpec, atSpecId));

                                            set.Add(at.GetElementType().MetadataToken);
                                        }
                                        else
                                        {
                                            // Benign: arrays of open generic type parameters (e.g. !!0[]) are
                                            // encoded inline in signatures and are never registered as TypeSpec
                                            // table rows. The element-type token added below is sufficient.
                                        }

                                        TypeReference elementType = at.GetElementType();
                                        if (elementType.FullName != "System.Void" && !elementType.IsPrimitive)
                                        {
                                            set.Add(elementType.MetadataToken);
                                        }
                                    }
                                    else if (parameterType is GenericInstanceType genericInstanceType)
                                    {
                                        set.Add(genericInstanceType.MetadataToken);
                                        set.Add(genericInstanceType.ElementType.MetadataToken);
                                    }
                                    else if (parameterType.MetadataType == MetadataType.Class
                                        || (parameterType.IsValueType && !parameterType.IsPrimitive))
                                    {
                                        set.Add(parameterType.MetadataToken);
                                    }

                                }

                                // after handling a GenericInstanceMethod, OK skip the other branches
                                continue;
                            }
                            // catch MethodSpecification operands too, before falling back to plain MethodReference
                            else if (i.Operand is MethodSpecification methodSpec)
                            {
                                // keep the MethodSpec itself
                                set.Add(methodSpec.MetadataToken);

                                // also pin the generic‐definition behind it, if any
                                if (methodSpec is GenericInstanceMethod gim)
                                {
                                    set.Add(gim.ElementMethod.MetadataToken);
                                }

                                // now capture its return‐type just like above
                                TypeReference returnType = (i.Operand as MethodReference).ReturnType;
                                if (returnType is ArrayType arrayType)
                                {
                                    if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(
                                        arrayType,
                                        out ushort arraySpecId))
                                    {
                                        set.Add(new MetadataToken(TokenType.TypeSpec, arraySpecId));
                                        set.Add(arrayType.GetElementType().MetadataToken);
                                    }
                                    else
                                    {
                                        Debug.Fail($"Missing Array TypeSpec for {arrayType}");
                                    }

                                    TypeReference elementType = arrayType.ElementType;
                                    if (elementType.FullName != "System.Void" && !elementType.IsPrimitive)
                                    {
                                        set.Add(elementType.MetadataToken);
                                    }
                                }
                                else if (returnType is GenericInstanceType gitRt)
                                {
                                    set.Add(gitRt.MetadataToken);
                                    set.Add(gitRt.ElementType.MetadataToken);
                                }
                                else if (returnType.MetadataType == MetadataType.Class
                                    || (returnType.IsValueType && !returnType.IsPrimitive))
                                {
                                    set.Add(returnType.MetadataToken);
                                }


                                // capture any parameters
                                foreach (ParameterDefinition p in ((MethodReference)i.Operand).Parameters)
                                {
                                    TypeReference typeReference = p.ParameterType;

                                    if (typeReference.IsArray)
                                    {
                                        set.Add(typeReference.MetadataToken);

                                        TypeReference e = typeReference.GetElementType();

                                        if (e.FullName != "System.Void" && !e.IsPrimitive)
                                        {
                                            set.Add(e.MetadataToken);
                                        }
                                    }
                                    else if (typeReference is GenericInstanceType genericInstanceType)
                                    {
                                        set.Add(genericInstanceType.MetadataToken);
                                        set.Add(genericInstanceType.ElementType.MetadataToken);
                                    }
                                    else if (typeReference.MetadataType == MetadataType.Class
                                        || (typeReference.IsValueType && !typeReference.IsPrimitive))
                                    {
                                        set.Add(typeReference.MetadataToken);
                                    }

                                }
                            }
                            else if (i.Operand is MethodReference methodReference)
                            {
                                // keep the MemberRef itself
                                set.Add(methodReference.MetadataToken);

                                // unconditionally pin its declaring type:
                                // if it's a generic instantiation, grab our fabricated TypeSpec
                                if (methodReference.DeclaringType is TypeSpecification ts
                                    && _tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(ts, out ushort tsRid))
                                {
                                    // add "fabricated" token for TypeSpec using the referenceId as RID
                                    set.Add(new MetadataToken(TokenType.TypeSpec, tsRid));
                                }
                                else
                                {
                                    // otherwise a naked TypeRef or TypeDef
                                    set.Add(methodReference.DeclaringType.MetadataToken);
                                }

                                // done here
                                continue;
                            }

                            else if (i.Operand is FieldReference
                                || i.Operand is TypeDefinition
                                || i.Operand is MethodSpecification
                                || i.Operand is TypeReference)
                            {
                                set.Add(((IMetadataTokenProvider)i.Operand).MetadataToken);

                                // the signature of a TypeSpec operand is written from these
                                if (i.Operand is TypeSpecification operandSpec)
                                {
                                    PinTypeSpecificationParts(operandSpec, set);
                                }
                            }
                            else if (i.OpCode.OperandType == OperandType.InlineType
                                || i.Operand is GenericInstanceType
                                || i.Operand is GenericParameter)
                            {
                                TypeReference opType = (TypeReference)i.Operand;
                                MetadataToken opToken = ((IMetadataTokenProvider)i.Operand).MetadataToken;

                                if (opToken.TokenType == TokenType.TypeSpec)
                                {
                                    // Cecil.Mono has a bug providing TypeSpecs Metadata tokens generic parameters,
                                    // so we need to check against our internal table and build one from it
                                    if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(
                                        opType,
                                        out ushort referenceId))
                                    {
                                        // add "fabricated" token for TypeSpec using the referenceId as RID
                                        set.Add(new MetadataToken(TokenType.TypeSpec, referenceId));
                                    }
                                    else
                                    {
                                        Debug.Fail($"Couldn't find a TypeSpec entry for {opType}");
                                    }

                                    // add the metadata token for the element type
                                    set.Add(opType.GetElementType().MetadataToken);
                                }
                                else
                                {
                                    set.Add(opToken);
                                }
                            }
                            else if (i.Operand is string s)
                            {
                                ushort stringId = _tablesContext.StringTable.GetOrCreateStringId(s);
                                set.Add(new MetadataToken(TokenType.String, stringId));
                            }
                            else if (i.Operand is MemberReference anyMemberRef)
                            {
                                // catch‐all for anything we didn't explicitly handle
                                set.Add(anyMemberRef.MetadataToken);
                            }
                        }

                        // exceptions
                        foreach (ExceptionHandler e in md.Body.ExceptionHandlers)
                        {
                            if (e.HandlerType != Mono.Cecil.Cil.ExceptionHandlerType.Filter)
                            {
                                if (e.CatchType != null)
                                {
                                    set.Add(((IMetadataTokenProvider)e.CatchType).MetadataToken);

                                    if (e.CatchType is TypeSpecification catchSpec)
                                    {
                                        PinTypeSpecificationParts(catchSpec, set);
                                    }
                                }
                            }
                        }
                    }

                    // attributes
                    foreach (CustomAttribute c in md.CustomAttributes)
                    {
                        if (!nanoTablesContext.ClassNamesToExclude.Contains(c.AttributeType.FullName) &&
                            c.AttributeType.IsToInclude())
                        {
                            set.Add(c.Constructor.MetadataToken);
                            AddAttributeEnumTypes(c, set);
                        }
                    }

                    break;

                case TokenType.InterfaceImpl:
                    // because we don't have an interface definition table
                    // have to do it the hard way: search the type definition that contains the interface
                    foreach (TypeDefinition t in _tablesContext.TypeDefinitionTable.Items)
                    {
                        InterfaceImplementation interfaceImplementation = t.Interfaces.FirstOrDefault(i => i.MetadataToken == token);
                        if (interfaceImplementation != null)
                        {
                            PinSupertype(interfaceImplementation.InterfaceType, set);
                            set.Add(t.MetadataToken);

                            break;
                        }
                    }

                    break;

                case TokenType.MethodSpec:
                    MethodSpecification ms = _tablesContext.MethodSpecificationTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (ms != null)
                    {
                        // pin the MethodSpec row itself
                        set.Add(token);

                        // pin the underlying generic‐method definition
                        MetadataToken methodDefTok = ms.MetadataToken;
                        set.Add(methodDefTok);

                        // pin its declaring type (TypeSpec or plain TypeRef)
                        TypeReference dt = ms.DeclaringType;

                        if (dt is TypeSpecification ts
                            && _tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(ts, out ushort typeSpecRefId))
                        {
                            // add "fabricated" token for TypeSpec using the referenceId as RID
                            set.Add(new MetadataToken(TokenType.TypeSpec, typeSpecRefId));
                            set.Add(ts.GetElementType().MetadataToken);
                            PinTypeSpecificationParts(ts, set);
                        }
                        else
                        {
                            set.Add(dt.MetadataToken);
                        }

                        // pin the RETURN type of this instantiation
                        TypeReference ret = ms.ReturnType;
                        if (ret is ArrayType arr)
                        {
                            if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(
                                arr.GetElementType(),
                                out ushort arrRid))
                            {
                                // add "fabricated" token for TypeSpec using the referenceId as RID
                                set.Add(new MetadataToken(TokenType.TypeSpec, arrRid));
                            }
                            else
                            {
                                Debug.Fail($"Missing Array TypeSpec for {arr}");
                            }

                            set.Add(arr.GetElementType().MetadataToken);
                        }
                        else if (ret is GenericInstanceType genericInstanceType)
                        {
                            set.Add(genericInstanceType.MetadataToken);
                            set.Add(genericInstanceType.ElementType.MetadataToken);
                        }
                        else if (ret.MetadataType == MetadataType.Class
                                 || (ret.IsValueType && !ret.IsPrimitive))
                        {
                            set.Add(ret.MetadataToken);
                        }


                        // pin each PARAMETER type as well
                        foreach (ParameterDefinition p in ms.Parameters)
                        {
                            TypeReference parameterType = p.ParameterType;

                            if (parameterType is ArrayType ap)
                            {
                                // same ArrayType-lookup as above
                                if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(
                                    ap,
                                    out ushort apRid))
                                {
                                    // add "fabricated" token for TypeSpec using the referenceId as RID
                                    set.Add(new MetadataToken(TokenType.TypeSpec, apRid));
                                }

                                set.Add(ap.GetElementType().MetadataToken);
                            }
                            else if (parameterType is GenericInstanceType genericInstanceType)
                            {
                                set.Add(genericInstanceType.MetadataToken);
                                set.Add(genericInstanceType.ElementType.MetadataToken);
                            }
                            else if (parameterType.MetadataType == MetadataType.Class
                                     || (parameterType.IsValueType && !parameterType.IsPrimitive))
                            {
                                set.Add(parameterType.MetadataToken);
                            }

                        }

                        // pin generic parameters, if any
                        foreach (TypeReference genericArgType in ((GenericInstanceMethod)ms)?.GenericArguments)
                        {
                            PinTypeSpecificationParts(genericArgType, set);
                        }
                    }
                    break;

                case TokenType.GenericParam:
                    GenericParameter gpar = _tablesContext.GenericParamsTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (gpar != null)
                    {
                        // need to add their constraints if, any
                        foreach (GenericParameterConstraint c in gpar.Constraints)
                        {
                            set.Add(c.MetadataToken);

                            if (c.ConstraintType.MetadataToken.RID != 0)
                            {
                                set.Add(c.ConstraintType.MetadataToken);
                            }

                            if (c.ConstraintType is TypeSpecification)
                            {
                                PinTypeSpecificationParts(c.ConstraintType, set);
                            }
                        }
                    }
                    break;

                case TokenType.AssemblyRef:
                case TokenType.String:
                case TokenType.GenericParamConstraint:
                    // we are good with these, nothing to do here
                    break;

                default:
                    Debug.Fail($"Unable to process token {token}.");
                    break;
            }

            return set;
        }

        private string TokenToString(int token)
        {
            return TokenToString(_tablesContext.AssemblyDefinition.MainModule.LookupToken(token).MetadataToken);
        }

        private string TokenToString(MetadataToken token)
        {
            StringBuilder output = new StringBuilder();

            switch (token.TokenType)
            {
                case TokenType.TypeRef:
                    TypeReference tr = _tablesContext.TypeReferencesTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (tr?.Scope != null)
                    {
                        output.Append(TokenToString(tr.Scope.MetadataToken));
                        if (tr.Scope.MetadataToken.TokenType is TokenType.TypeRef)
                        {
                            output.Append(".");
                        }
                    }

                    output.Append(tr?.FullName);
                    break;

                case TokenType.TypeDef:
                    TypeReference td = _tablesContext.TypeDefinitionTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (td?.DeclaringType != null)
                    {
                        output.Append(TokenToString(td.DeclaringType.MetadataToken));
                        output.Append("+");

                        output.Append(td.Name);
                    }
                    else
                    {
                        output.Append(td?.FullName);
                    }

                    break;

                case TokenType.Field:
                    FieldDefinition fd = _tablesContext.FieldsTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (fd?.DeclaringType != null)
                    {
                        output.Append(TokenToString(fd.DeclaringType.MetadataToken));
                        output.Append("::");
                    }

                    output.Append(fd?.Name);
                    break;

                case TokenType.GenericParam:
                    GenericParameter gp = _tablesContext.GenericParamsTable.Items.FirstOrDefault(g => g.MetadataToken == token);

                    output.Append($"[GenericParam 0x{token.ToUInt32().ToString("X8")}]");

                    if (gp?.DeclaringType != null)
                    {
                        output.Append(TokenToString(gp.DeclaringType.MetadataToken));
                        output.Append("::");
                    }
                    else if (gp?.DeclaringMethod != null)
                    {
                        output.Append(TokenToString(gp.DeclaringMethod.MetadataToken));
                        output.Append("::");
                    }

                    output.Append(gp?.Name);

                    break;

                case TokenType.Method:
                    MethodDefinition md = _tablesContext.MethodDefinitionTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (md?.DeclaringType != null)
                    {
                        output.Append(TokenToString(md.DeclaringType.MetadataToken));
                        output.Append("::");
                    }

                    output.Append(md?.Name);

                    break;

                case TokenType.InterfaceImpl:

                    // because we don't have an interface definition table
                    // have to do it the hard way: search the type definition that contains the interface
                    foreach (TypeDefinition t in _tablesContext.TypeDefinitionTable.Items)
                    {
                        InterfaceImplementation ii = t.Interfaces.FirstOrDefault(i => i.MetadataToken == token);
                        if (ii != null)
                        {
                            string classToken = TokenToString(t.MetadataToken);
                            string interfaceToken = TokenToString(ii.InterfaceType.MetadataToken);

                            output.Append($"[{classToken} implements {interfaceToken}]");

                            break;
                        }
                    }

                    break;

                case TokenType.MemberRef:

                    TypeReference typeRef = null;
                    string typeName = string.Empty;

                    // try to find a method reference
                    MethodReference mr = _tablesContext.MethodReferencesTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (mr != null)
                    {
                        typeRef = mr.DeclaringType;
                        typeName = mr.Name;
                    }
                    else
                    {
                        // try now with field references
                        FieldReference fr = _tablesContext.FieldReferencesTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                        if (fr != null)
                        {
                            typeRef = fr.DeclaringType;
                            typeName = fr.Name;
                        }
                        else
                        {
                            // try now with generic parameters
                            TypeReference gr = _tablesContext.GenericParamsTable.Items.FirstOrDefault(g => g.MetadataToken == token);

                            if (gr != null)
                            {
                                typeRef = gr.DeclaringType;
                                typeName = gr.Name;
                            }
                        }
                    }

                    Debug.Assert(typeRef != null);
                    Debug.Assert(typeName != string.Empty);

                    if (typeRef != null)
                    {
                        output.Append(TokenToString(typeRef.MetadataToken));
                        output.Append("::");
                    }

                    output.Append(typeName);
                    break;

                case TokenType.ModuleRef:
                    // TODO
                    break;


                case TokenType.TypeSpec:
                    output.Append($"[TypeSpec 0x{token.ToUInt32().ToString("X8")}]");
                    break;

                case TokenType.AssemblyRef:
                    AssemblyNameReference ar = _tablesContext.AssemblyReferenceTable.Items.FirstOrDefault(i => i.MetadataToken == token);

                    if (ar != null)
                    {
                        output.Append($"[{ar.Name}]");
                    }
                    break;

                case TokenType.String:
                    string sr = _tablesContext.StringTable.TryGetString((ushort)token.RID);

                    if (sr != null)
                    {
                        output.Append($"'{sr}'");
                    }
                    break;

                case TokenType.MethodSpec:
                    output.Append($"[MethodSpec 0x{token.ToUInt32().ToString("X8")}]");
                    break;

                case TokenType.GenericParamConstraint:
                    output.Append($"[GenericParamConstraint 0x{token.ToUInt32().ToString("X8")}]");
                    break;

                default:
                    Debug.Fail($"Unable to process token {token}.");
                    break;
            }

            // output token ID if empty
            if (output.Length == 0)
            {
                output.Append($"[0x{token.ToUInt32().ToString("X8")}]");
            }

            return output.ToString();
        }

        public void Write(string fileName)
        {
            var pdbxWriter = new nanoPdbxFileWriter(_tablesContext);
            pdbxWriter.Write(fileName);
        }

        /// <summary>
        /// Count of tables in the assembly
        /// </summary>
        static public int TablesCount => 0x12;

        internal static IEnumerable<InanoTable> GetTables(
            nanoTablesContext context)
        {
            //////////////////////////////////////////////////
            // order matters and must follow CLR_TABLESENUM //
            //////////////////////////////////////////////////

            //////////////////////////////////////////////////////////////
            // update count property above whenever changing the tables //
            //////////////////////////////////////////////////////////////

            yield return context.AssemblyReferenceTable;

            yield return context.TypeReferencesTable;

            yield return context.FieldReferencesTable;

            yield return context.MethodReferencesTable;

            yield return context.TypeDefinitionTable;

            yield return context.FieldsTable;

            yield return context.MethodDefinitionTable;

            yield return context.GenericParamsTable;

            yield return context.MethodSpecificationTable;

            yield return context.TypeSpecificationsTable;

            yield return context.AttributesTable;

            yield return context.ResourcesTable;

            yield return context.ResourceDataTable;

            context.ByteCodeTable.UpdateStringTable();
            context.StringTable.GetOrCreateAssemblyNameId(
                context.AssemblyDefinition.Name.Name);

            yield return context.StringTable;

            yield return context.SignaturesTable;

            yield return context.ByteCodeTable;

            yield return context.ResourceFileTable;

            yield return nanoEmptyTable.Instance;
        }

        /// <summary>
        /// Pins a base type or an implemented interface.
        /// </summary>
        private void PinSupertype(TypeReference t, HashSet<MetadataToken> set)
        {
            set.Add(t.MetadataToken);

            // the signature of a generic one is written from its parts
            if (t is TypeSpecification)
            {
                PinTypeSpecificationParts(t, set);
            }
        }

        /// <summary>
        /// Pins the types that a TypeSpecification signature refers to: element types and generic arguments.
        /// </summary>
        /// <param name="pinTypeSpecs">Also pins the TypeSpec of every generic instance found, in the same traversal.</param>
        private void PinTypeSpecificationParts(TypeReference t, HashSet<MetadataToken> set, bool pinTypeSpecs = false)
        {
            if (t is GenericInstanceType git)
            {
                if (pinTypeSpecs
                    && _tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(git, out ushort specRid))
                {
                    set.Add(new MetadataToken(TokenType.TypeSpec, specRid));
                }

                foreach (TypeReference arg in git.GenericArguments)
                {
                    PinTypeSpecificationParts(arg, set, pinTypeSpecs);
                }

                PinTypeSpecificationParts(git.ElementType, set, pinTypeSpecs);
            }
            else if (t is IModifierType modifier)
            {
                PinTypeSpecificationParts(modifier.ModifierType, set, pinTypeSpecs);
                PinTypeSpecificationParts(((TypeSpecification)t).ElementType, set, pinTypeSpecs);
            }
            else if (t is TypeSpecification ts)
            {
                PinTypeSpecificationParts(ts.ElementType, set, pinTypeSpecs);
            }
            else if (!(t is GenericParameter)
                     && (t.MetadataType == MetadataType.Class
                         || (t.IsValueType && !t.IsPrimitive)))
            {
                set.Add(t.MetadataToken);
            }
        }

        /// <summary>
        /// Pins any TypeReference into your dependency set: classes, structs, array-of-generics, etc.
        /// </summary>
        private void PinType(TypeReference t, HashSet<MetadataToken> set)
        {
            if (t is ArrayType at)
            {
                // arrays → use your fabricated TypeSpec
                if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(at, out ushort arrRid))
                {
                    set.Add(new MetadataToken(TokenType.TypeSpec, arrRid));
                }
                else
                {
                    Debug.Fail($"Missing Array TypeSpec for {at}");
                }

                // then pin the element
                TypeReference elem = at.ElementType;
                if (elem.MetadataType != MetadataType.Void && !elem.IsPrimitive)
                {
                    set.Add(elem.MetadataToken);
                }
            }
            else if (t is TypeSpecification ts)
            {
                // generic instances, pointers, by-ref, modifiers → TypeSpec + element
                if (_tablesContext.TypeSpecificationsTable.TryGetTypeReferenceId(ts, out ushort specRid))
                {
                    set.Add(new MetadataToken(TokenType.TypeSpec, specRid));
                }
                else
                {
                    Debug.Fail($"Missing TypeSpec for {ts}");
                }

                set.Add(ts.GetElementType().MetadataToken);
            }
            else if (t.MetadataType == MetadataType.Class
                     || (t.IsValueType && !t.IsPrimitive))
            {
                // plain class or struct
                set.Add(t.MetadataToken);
            }
        }

    }
}
