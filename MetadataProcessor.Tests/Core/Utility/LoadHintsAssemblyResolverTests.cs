// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace nanoFramework.Tools.MetadataProcessor.Tests.Core.Utility
{
    [TestClass]
    public class LoadHintsAssemblyResolverTests
    {
        [TestMethod]
        public void ConstructorTest()
        {
            // test
            using (var iut = new LoadHintsAssemblyResolver(new Dictionary<string, string>()))
            {
                // no op
            }
        }

        [TestMethod]
        public void ResolveSomethingKnownTest()
        {
            DoResolveSomethingKnownTest((iut, assemblyNameReference) =>
            {
                // test
                Mono.Cecil.AssemblyDefinition ret = iut.Resolve(assemblyNameReference);
                return ret;
            });

        }

        [TestMethod]
        public void ResolveSomethingKnownWithReaderParamTest()
        {
            DoResolveSomethingKnownTest((iut, assemblyNameReference) =>
            {
                Mono.Cecil.AssemblyDefinition ret = null;

                var readerParameters = new Mono.Cecil.ReaderParameters();

                // test
                ret = iut.Resolve(assemblyNameReference, readerParameters);

                return ret;
            });
        }

        [TestMethod]
        public void DisposeReleasesCachedAssemblies()
        {
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            Mono.Cecil.AssemblyDefinition resolved = null;
            try
            {
                string source = GetType().Assembly.Location;
                string dependency = Path.Combine(directory, "dependency.dll");
                File.Copy(source, dependency);
                string name = GetType().Assembly.GetName().Name;
                var reference = new Mono.Cecil.AssemblyNameReference(name, new Version(1, 0));
                var hints = new Dictionary<string, string> { [name] = dependency };

                for (int i = 0; i < 2; i++)
                {
                    using (var resolver = new LoadHintsAssemblyResolver(hints))
                    {
                        resolved = resolver.Resolve(reference);
                        Assert.AreSame(resolved, resolver.Resolve(reference, new Mono.Cecil.ReaderParameters()));
                        Assert.ThrowsExactly<IOException>(() => File.Copy(source, dependency, true));
                        resolver.Dispose();
                        resolver.Dispose();
                        File.Copy(source, dependency, true);
                    }

                    File.Copy(source, dependency, true);
                }
            }
            finally
            {
                resolved?.Dispose();
                Directory.Delete(directory, true);
            }
        }

        private void DoResolveSomethingKnownTest(Func<LoadHintsAssemblyResolver, Mono.Cecil.AssemblyNameReference, Mono.Cecil.AssemblyDefinition> resolveFuncToTest)
        {
            var thisAssemblyName = this.GetType().Assembly.GetName();
            var assemblyNameReference = new Mono.Cecil.AssemblyNameReference(thisAssemblyName.Name, thisAssemblyName.Version);

            var loadHints = new Dictionary<string, string>();
            loadHints.Add(thisAssemblyName.Name, this.GetType().Assembly.Location);

            using (var iut = new LoadHintsAssemblyResolver(loadHints))
            {
                var r = resolveFuncToTest(iut, assemblyNameReference);

                Assert.IsNotNull(r);
                Assert.AreEqual(thisAssemblyName.FullName, r.FullName);
            }
        }

        [TestMethod]
        public void ResolveSomethingWeirdTest()
        {
            DoResolveSomethingWeirdTest((iut, assemblyNameReference) =>
            {
                // test
                Mono.Cecil.AssemblyDefinition ret = iut.Resolve(assemblyNameReference);
                return ret;
            });
        }

        [TestMethod]
        public void ResolveSomethingWeirdWithReaderParamTest()
        {
            DoResolveSomethingWeirdTest((iut, assemblyNameReference) =>
            {
                Mono.Cecil.AssemblyDefinition ret = null;

                var readerParameters = new Mono.Cecil.ReaderParameters();

                // test
                ret = iut.Resolve(assemblyNameReference, readerParameters);

                return ret;
            });
        }

        [TestMethod]
        public void ResolveSomethingInReferencedClassTest()
        {
            DoResolveSomethingInReferencedClassTest((iut, assemblyNameReference) =>
            {
                Mono.Cecil.AssemblyDefinition ret = null;

                var readerParameters = new Mono.Cecil.ReaderParameters();

                // test
                ret = iut.Resolve(assemblyNameReference, readerParameters);

                return ret;
            });
        }

        private void DoResolveSomethingWeirdTest(Func<LoadHintsAssemblyResolver, Mono.Cecil.AssemblyNameReference, Mono.Cecil.AssemblyDefinition> resolveFuncToTest)
        {
            var weirdAssemblyName = Guid.NewGuid().ToString("N");
            var thisAssembly = this.GetType().Assembly;
            var loadHints = new Dictionary<string, string>();

            var assemblyNameReference = new Mono.Cecil.AssemblyNameReference(weirdAssemblyName, new Version(999, 999));

            using (var iut = new LoadHintsAssemblyResolver(loadHints))
            {
                try
                {
                    var r = resolveFuncToTest(iut, assemblyNameReference);
                    Assert.Fail("no exception thrown");
                }
                catch
                {
                    // no op
                }
            }

            loadHints.Add(weirdAssemblyName, thisAssembly.Location);

            using (var iut = new LoadHintsAssemblyResolver(loadHints))
            {
                // test
                var r = resolveFuncToTest(iut, assemblyNameReference);

                Assert.IsNotNull(r);
                Assert.AreEqual(r.FullName, thisAssembly.FullName);
            }
        }


        private void DoResolveSomethingInReferencedClassTest(Func<LoadHintsAssemblyResolver, Mono.Cecil.AssemblyNameReference, Mono.Cecil.AssemblyDefinition> resolveFuncToTest)
        {
            var referencedClassAssemblyName = "TestNFClassLibrary";
            var thisAssembly = this.GetType().Assembly;
            var loadHints = new Dictionary<string, string>();

            var assemblyNameReference = new Mono.Cecil.AssemblyNameReference(referencedClassAssemblyName, new Version(999, 999));

            using (var iut = new LoadHintsAssemblyResolver(loadHints))
            {
                try
                {
                    var r = resolveFuncToTest(iut, assemblyNameReference);
                    Assert.Fail("no exception thrown");
                }
                catch
                {
                    // no op
                }
            }

            loadHints.Add(referencedClassAssemblyName, thisAssembly.Location);

            using (var iut = new LoadHintsAssemblyResolver(loadHints))
            {
                // test
                var r = resolveFuncToTest(iut, assemblyNameReference);

                Assert.IsNotNull(r);
                Assert.AreEqual(r.FullName, thisAssembly.FullName);
            }
        }

    }
}
