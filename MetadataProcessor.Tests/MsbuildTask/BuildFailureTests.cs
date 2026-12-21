// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CliWrap;
using Microsoft.Build.Framework;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace nanoFramework.Tools.MetadataProcessor.Tests.MsbuildTask
{
    // A failed run has to be reported and can't leave output behind that looks valid.
    [TestClass]
    public class BuildFailureTests
    {
        private sealed class BuildEngine : IBuildEngine
        {
            public List<string> Errors { get; } = new List<string>();

            public bool ContinueOnError => false;

            public int LineNumberOfTaskNode => 0;

            public int ColumnNumberOfTaskNode => 0;

            public string ProjectFileOfTaskNode => string.Empty;

            public void LogErrorEvent(BuildErrorEventArgs e) => Errors.Add(e.Message);

            public void LogWarningEvent(BuildWarningEventArgs e)
            {
            }

            public void LogMessageEvent(BuildMessageEventArgs e)
            {
            }

            public void LogCustomEvent(CustomBuildEventArgs e)
            {
            }

            public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs) => false;
        }

        private string _directory;

        private string Input => Path.Combine(_directory, "mscorlib.dll");

        private string Output => Path.Combine(_directory, "mscorlib.pe");

        private string Pdbx => Path.ChangeExtension(Output, "pdbx");

        [TestInitialize]
        public void CreateDirectory()
        {
            _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            File.Copy(Path.Combine(Path.GetDirectoryName(TestObjectHelper.NFAppFullPath), "mscorlib.dll"), Input);
        }

        [TestCleanup]
        public void DeleteDirectory()
        {
            Directory.Delete(_directory, true);
        }

        // the PDBX is written after the PE: a directory in its place fails the build at that point
        [TestMethod]
        public void Task_FailureAfterThePeIsWritten_DeletesTheOutput()
        {
            Directory.CreateDirectory(Pdbx);

            Assert.IsFalse(RunTask(Input, out BuildEngine engine));

            Assert.AreNotEqual(0, engine.Errors.Count);
            Assert.IsFalse(File.Exists(Output), "PE left behind");
        }

        [TestMethod]
        public void Task_ParseFailure_DeletesTheOutputOfAPreviousBuild()
        {
            File.WriteAllText(Output, "stale");
            File.WriteAllText(Pdbx, "stale");

            Assert.IsFalse(RunTask(Path.Combine(_directory, "missing.dll"), out BuildEngine _));

            Assert.IsFalse(File.Exists(Output), "PE left behind");
            Assert.IsFalse(File.Exists(Pdbx), "PDBX left behind");
        }

        [TestMethod]
        public void Task_OutputThatCannotBeDeleted_StillDeletesTheOthers()
        {
            File.WriteAllText(Output, "stale");
            File.WriteAllText(Pdbx, "stale");

            using (File.Open(Output, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.IsFalse(RunTask(Path.Combine(_directory, "missing.dll"), out BuildEngine _));
            }

            Assert.IsFalse(File.Exists(Pdbx), "PDBX left behind");
        }

        [TestMethod]
        public void Task_Success_KeepsTheOutput()
        {
            Assert.IsTrue(RunTask(Input, out BuildEngine _));

            Assert.IsTrue(File.Exists(Output));
            Assert.IsTrue(File.Exists(Pdbx));
        }

        [TestMethod]
        public void Console_FailureAfterThePeIsWritten_FailsAndDeletesTheOutput()
        {
            Directory.CreateDirectory(Pdbx);

            Assert.AreNotEqual(0, RunConsole(Input));
            Assert.IsFalse(File.Exists(Output), "PE left behind");
        }

        [TestMethod]
        public void Console_ParseFailure_DeletesTheOutputOfAPreviousBuild()
        {
            File.WriteAllText(Output, "stale");

            Assert.AreNotEqual(0, RunConsole(Path.Combine(_directory, "missing.dll")));
            Assert.IsFalse(File.Exists(Output), "PE left behind");
        }

        [TestMethod]
        public void Console_Failure_DoesNotTakeAnOperandForAnOption()
        {
            string bystander = Path.Combine(_directory, "bystander.pe");
            File.WriteAllText(bystander, "keep");

            Assert.AreNotEqual(0, RunConsole(Path.Combine(_directory, "missing.dll"), "-loadHints", "-compile", bystander));
            Assert.IsTrue(File.Exists(bystander), "operand deleted");
        }

        [TestMethod]
        public void Console_Success_KeepsTheOutput()
        {
            Assert.AreEqual(0, RunConsole(Input));
            Assert.IsTrue(File.Exists(Output));
        }

        private static string BuiltFile(string project, string framework, string file)
        {
            // TestExecutionLocation is MetadataProcessor.Tests\bin\<configuration>
            string location = TestObjectHelper.TestExecutionLocation;

            return Path.GetFullPath(Path.Combine(location, "..", "..", "..", project, "bin", TestObjectHelper.Configuration, framework, file));
        }

        private bool RunTask(string input, out BuildEngine engine)
        {
            engine = new BuildEngine();

            // loaded by path: this assembly is signed and the one of the task isn't, so it can't be referenced
            Type taskType = System.Reflection.Assembly.LoadFrom(BuiltFile("MetadataProcessor.MsBuildTask", "net472", "nanoFramework.Tools.MetadataProcessor.MsBuildTask.dll"))
                .GetType("nanoFramework.Tools.MetadataProcessor.MsBuildTask.MetaDataProcessorTask", true);

            var task = (ITask)Activator.CreateInstance(taskType);
            task.BuildEngine = engine;
            taskType.GetProperty("Parse").SetValue(task, input);
            taskType.GetProperty("Compile").SetValue(task, Output);
            taskType.GetProperty("IsCoreLibrary").SetValue(task, true);

            return task.Execute();
        }

        private int RunConsole(string input, params string[] before)
        {
            var arguments = new List<string>(before) { "-parse", input, "-compile", Output, "true" };

            return Cli.Wrap(BuiltFile("MetadataProcessor.Console", string.Empty, "nanoFramework.Tools.MetadataProcessor.exe"))
                .WithArguments(arguments)
                .WithValidation(CommandResultValidation.None)
                .ExecuteAsync()
                .GetAwaiter()
                .GetResult()
                .ExitCode;
        }
    }
}
