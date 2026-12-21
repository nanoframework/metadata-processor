// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Xml;
using Mono.Cecil;
using nanoFramework.Tools.MetadataProcessor.Core;

namespace nanoFramework.Tools.MetadataProcessor.Console
{
    internal static class MainClass
    {
        private sealed class MetadataProcessor
        {
            private readonly IDictionary<string, string> _loadHints =
                new Dictionary<string, string>(StringComparer.Ordinal);

            private AssemblyDefinition _assemblyDefinition;
            private nanoAssemblyBuilder _assemblyBuilder;

            internal string PeFileName;

            internal bool Verbose { get; set; }

            internal bool VerboseMinimize { get; set; }

            public bool DumpMetadata { get; internal set; } = false;

            public void Parse(string fileName)
            {
                try
                {
                    if (Verbose) System.Console.WriteLine("Parsing assembly...");

                    _assemblyDefinition = AssemblyDefinition.ReadAssembly(fileName,
                        new ReaderParameters { AssemblyResolver = new LoadHintsAssemblyResolver(_loadHints) });
                }
                catch (Exception)
                {
                    System.Console.Error.WriteLine(
                        "Unable to parse input assembly file '{0}' - check if path and file exists.", fileName);
                    throw;
                }
            }

            public void Compile(
                string fileName,
                bool isCoreLibrary)
            {
                try
                {
                    if (Verbose) System.Console.WriteLine("Compiling assembly...");

                    _assemblyBuilder = new nanoAssemblyBuilder(_assemblyDefinition, VerboseMinimize, isCoreLibrary);

                    using (var stream = File.Open(Path.ChangeExtension(fileName, "tmp"), FileMode.Create, FileAccess.ReadWrite))
                    using (var writer = new BinaryWriter(stream))
                    {
                        _assemblyBuilder.Write(GetBinaryWriter(writer));
                    }
                }
                catch (Exception)
                {
                    System.Console.Error.WriteLine(
                        $"Unable to compile output assembly file '{fileName}' - check parse command results.");
                    throw;
                }

                try
                {
                    // OK to delete tmp PE file
                    File.Delete(Path.ChangeExtension(fileName, "tmp"));

                    if (Verbose) System.Console.WriteLine("Minimizing assembly...");

                    _assemblyBuilder.Minimize();

                    if (Verbose) System.Console.WriteLine("Recompiling assembly...");

                    using (var stream = File.Open(fileName, FileMode.Create, FileAccess.ReadWrite))
                    using (var writer = new BinaryWriter(stream))
                    {
                        _assemblyBuilder.Write(GetBinaryWriter(writer));
                    }

                    _assemblyBuilder.Write(Path.ChangeExtension(fileName, "pdbx"));

                    if (DumpMetadata)
                    {
                        nanoDumperGenerator dumper = new nanoDumperGenerator(
                            _assemblyBuilder.TablesContext,
                            Path.ChangeExtension(fileName, "dump.txt"));
                        dumper.DumpAll();
                    }
                }
                catch (Exception)
                {
                    System.Console.Error.WriteLine($"Exception minimizing assembly.");
                    throw;
                }
            }

            private nanoBinaryWriter GetBinaryWriter(BinaryWriter writer)
            {
                return nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer);
            }

            public void AddLoadHint(
                string assemblyName,
                string assemblyFileName)
            {
                _loadHints[assemblyName] = assemblyFileName;
            }

            public void GenerateSkeleton(
                string file,
                string name,
                string project,
                bool withoutInteropCode,
                bool isCoreLibrary)
            {
                try
                {
                    if (Verbose) System.Console.WriteLine("Generating skeleton files...");

                    var skeletonGenerator = new nanoSkeletonGenerator(
                        _assemblyBuilder.TablesContext,
                        file,
                        name,
                        project,
                        withoutInteropCode,
                        isCoreLibrary);

                    skeletonGenerator.GenerateSkeleton();
                }
                catch (Exception)
                {
                    System.Console.Error.WriteLine("Unable to generate skeleton files.");
                    throw;
                }
            }

            public void GenerateDependency(string fileName)
            {
                try
                {
                    var dependencyGenerator = new nanoDependencyGenerator(
                        _assemblyDefinition,
                        _assemblyBuilder.TablesContext,
                        fileName);

                    using (var writer = XmlWriter.Create(fileName))
                    {
                        dependencyGenerator.Write(writer);
                    }
                }
                catch (Exception)
                {
                    System.Console.Error.WriteLine(
                        "Unable to generate and write dependency graph for assembly file '{0}'.", fileName);
                    throw;
                }
            }
        }

        public static void Main(string[] args)
        {
            try
            {
                Run(args);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;

                System.Console.Error.WriteLine(ex.ToString());
                DeleteOutputs(args);
            }
        }

        // includes the outputs of a previous run: none of them can be taken as the result of this one
        private static void DeleteOutputs(string[] args)
        {
            for (var i = 0; i < args.Length; ++i)
            {
                var arg = args[i].ToLower(CultureInfo.InvariantCulture);

                if (i + 1 < args.Length)
                {
                    try
                    {
                        if (arg == "-compile")
                        {
                            nanoBuildOutputs.Delete(args[i + 1]);
                        }
                        else if (arg == "-generatedependency")
                        {
                            File.Delete(args[i + 1]);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Console.Error.WriteLine(ex.ToString());
                    }
                }

                // operands aren't options
                i += OperandCount(arg);
            }
        }

        private static int OperandCount(string option)
        {
            switch (option)
            {
                case "-parse":
                case "-generatedependency":
                    return 1;

                case "-compile":
                case "-loadhints":
                    return 2;

                case "-generateskeleton":
                    return 4;

                default:
                    return 0;
            }
        }

        private static void Run(string[] args)
        {
            FileVersionInfo fileVersion = FileVersionInfo.GetVersionInfo(System.Reflection.Assembly.GetExecutingAssembly().Location);

            bool isCoreLibrary = false;

            // output header to console
            System.Console.WriteLine($"nanoFramework MetadataProcessor Utility v{fileVersion.ToString()}");
            System.Console.WriteLine("Copyright (c) 2019 nanoFramework project contributors");
            System.Console.WriteLine();
            System.Console.WriteLine("For documentation, report issues and support visit our GitHub repo: www.github.com\\nanoFramework");
            System.Console.WriteLine();
            System.Console.WriteLine();

            var md = new MetadataProcessor();

            for (var i = 0; i < args.Length; ++i)
            {
                var arg = args[i].ToLower(CultureInfo.InvariantCulture);

                if ((arg == "-h" ||
                    arg == "-help" ||
                    arg == "?") &&
                    (i + 1 < args.Length))
                {
                    System.Console.WriteLine("");
                    System.Console.WriteLine("-parse <path-to-assembly-file>                        Analyses .NET assembly.");
                    System.Console.WriteLine("-compile <path-to-PE-file> <isCoreLibrary>            Compiles an assembly into nanoCLR format and (true/false) if this it's a core library.");
                    System.Console.WriteLine("-loadHints <assembly-name> <path-to-assembly-file>    Loads one (or more) assembly file(s) as a dependency(ies).");
                    System.Console.WriteLine("-generateskeleton                                     Generate skeleton files with stubs to add native code for an assembly.");
                    System.Console.WriteLine("-generateDependency                                   Generates an XML file with the relationship between assemblies.");
                    System.Console.WriteLine("-verbose                                              Outputs each command before executing it.");
                    System.Console.WriteLine("-verboseMinimize                                      Turns on verbose level for the minimization phase.");
                    System.Console.WriteLine("-dump_all                                             Generates a report of an assembly's metadata.");
                    System.Console.WriteLine("");
                }
                else if (arg == "-parse" && i + 1 < args.Length)
                {
                    md.Parse(args[i + 1]);
                    i += OperandCount(arg);
                }
                else if (arg == "-compile" && i + 2 < args.Length)
                {
                    if (!bool.TryParse(args[i + 2], out isCoreLibrary))
                    {
                        throw new ArgumentException("Bad parameter for compile. IsCoreLib options has to be 'true' or 'false'.");
                    }

                    md.PeFileName = args[i + 1];

                    md.Compile(md.PeFileName, isCoreLibrary);

                    i += OperandCount(arg);
                }
                else if (arg == "-verbose")
                {
                    md.Verbose = true;
                }
                else if (arg == "-verboseminimize" && i + 1 < args.Length)
                {
                    md.VerboseMinimize = true;
                }
                else if (arg == "-loadhints" && i + 2 < args.Length)
                {
                    md.AddLoadHint(args[i + 1], args[i + 2]);
                    i += OperandCount(arg);
                }
                else if (arg == "-generateskeleton" && i + 2 < args.Length)
                {
                    // fill in arguments
                    string file = args[i + 1];
                    string name = args[i + 2];
                    string project = args[i + 3];
                    bool withoutInteropCode = false;

                    if (!bool.TryParse(args[i + 4], out withoutInteropCode))
                    {
                        throw new ArgumentException("Bad parameter for generateSkeleton. Generate code without Interop support has to be 'true' or 'false'.");
                    }

                    md.GenerateSkeleton(
                        file,
                        name,
                        project,
                        withoutInteropCode,
                        isCoreLibrary);

                    i += OperandCount(arg);
                }
                else if (arg == "-generatedependency" && i + 1 < args.Length)
                {
                    md.GenerateDependency(args[i + 1]);
                    i += OperandCount(arg);
                }
                else if (arg == "-dump_all" && i + 1 < args.Length)
                {
                    md.DumpMetadata = true;
                }
                else
                {
                    System.Console.Error.WriteLine("Unknown command line option '{0}' ignored.", arg);
                }
            }
        }
    }
}
