// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using System.Resources;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Mono.Cecil;

namespace nanoFramework.Tools.MetadataProcessor.Tests.Core
{
    [TestClass]
    public class nanoAssemblyBuilderTests
    {
        [TestMethod]
        public void AssemblyTablesCountTest()
        {
            var nanoTablesContext = TestObjectHelper.GetTestNFAppNanoTablesContext();

            Assert.IsTrue(
                nanoAssemblyBuilder.GetTables(nanoTablesContext).Count() == nanoAssemblyBuilder.TablesCount,
                "Tables count from context doesn't match the nanoAssemblyBuilder.TablesCount property.");

            Assert.IsTrue(
                nanoAssemblyBuilder.GetTables(nanoTablesContext).Count() == Enum.GetNames(typeof(NanoClrTable)).Length,
                "Tables count from context doesn't match number of items in CLR Tables enum.");
        }

        [TestMethod]
        public void WriteHandlesPartialCrcReads()
        {
            using (var normalStream = new MemoryStream())
            using (var partialStream = new PartialReadStream(3))
            {
                nanoAssemblyBuilder normalBuilder = WriteAssembly(normalStream);
                nanoAssemblyBuilder partialBuilder = WriteAssembly(partialStream);

                CollectionAssert.AreEqual(normalStream.ToArray(), partialStream.ToArray());
                Assert.AreEqual(normalBuilder.LastAssemblyCrc32, partialBuilder.LastAssemblyCrc32);
                Assert.AreEqual(normalBuilder.LastHeaderCrc32, partialBuilder.LastHeaderCrc32);
                Assert.AreEqual(normalStream.Position, partialStream.Position);
            }
        }

        [TestMethod]
        public void WriteFailsWhenCrcReadEndsEarly()
        {
            using (var stream = new PartialReadStream(2, 2))
            {
                Assert.ThrowsExactly<EndOfStreamException>(() => WriteAssembly(stream));
            }
        }

        [TestMethod]
        public void LegacyEmbeddedResourcesProduceExpectedPe()
        {
            byte[] pe = WriteLegacyResourcesAssembly(null);
            int resources = (int)BitConverter.ToUInt32(pe, 36 + 11 * 4);
            int data = (int)BitConverter.ToUInt32(pe, 36 + 12 * 4);
            int strings = (int)BitConverter.ToUInt32(pe, 36 + 13 * 4);
            int files = (int)BitConverter.ToUInt32(pe, 36 + 16 * 4);
            int filesEnd = (int)BitConverter.ToUInt32(pe, 36 + 17 * 4) - pe[108 + 16];
            Assert.AreEqual(24, filesEnd - files);
            AssertFile(pe, files, strings, "Legacy.nanoresources", 3, 0);
            AssertResource(pe, resources, data, 0, -23964, 4, new byte[] { 17, 34, 51, 68, 85 });
            AssertResource(pe, resources, data, 1, -12689, 1, new byte[]
            {
                2, 0, 0, 0, 2, 0, 0, 0, 0, 0, 16, 0, 0, 248, 0, 70, 24, 64, 24, 166
            });
            AssertResource(pe, resources, data, 2, 3317, 3, Encoding.UTF8.GetBytes("legacy text\0"));
            Assert.AreEqual((short)0x7fff, BitConverter.ToInt16(pe, resources + 3 * 8));
        }

        [TestMethod]
        public void MatchingImportedFilePreservesLegacyPe()
        {
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "Legacy.nanoresources");
                WriteNanoResources(path, new[]
                {
                    (Id: (short)123, Kind: (byte)4, Data: new byte[] { 99, 98, 97 }),
                    (Id: (short)124, Kind: (byte)3, Data: Encoding.UTF8.GetBytes("ignored\0"))
                }, interleaved: true);
                CollectionAssert.AreEqual(WriteLegacyResourcesAssembly(null), WriteLegacyResourcesAssembly(path));
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void ImportedResourcesWithoutEmbeddedFilesReachPe()
        {
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "Only.nanoresources");
                WriteNanoResources(path, new[]
                {
                    (Id: (short)4, Kind: (byte)4, Data: new byte[] { 1, 2, 3 }),
                    (Id: (short)8, Kind: (byte)1, Data: new byte[] { 4, 5 })
                });
                var assembly = TestObjectHelper.GetTestNFAppAssemblyDefinitionWithLoadHints();
                assembly.MainModule.Resources.Clear();
                var builder = new nanoAssemblyBuilder(assembly, false);
                builder.TablesContext.ImportedResourceFiles.Add(nanoResourcesTable.ReadImportedResourceFile(path));
                using (var initial = new MemoryStream())
                using (var writer = new BinaryWriter(initial))
                {
                    builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer));
                }
                builder.Minimize();
                using (var final = new MemoryStream())
                using (var writer = new BinaryWriter(final))
                {
                    builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer));
                    byte[] pe = final.ToArray();
                    int resources = (int)BitConverter.ToUInt32(pe, 36 + 11 * 4);
                    int data = (int)BitConverter.ToUInt32(pe, 36 + 12 * 4);
                    int strings = (int)BitConverter.ToUInt32(pe, 36 + 13 * 4);
                    int files = (int)BitConverter.ToUInt32(pe, 36 + 16 * 4);
                    AssertFile(pe, files, strings, "Only.nanoresources", 2, 0);
                    AssertResource(pe, resources, data, 0, 4, 4, new byte[] { 1, 2, 3 });
                    AssertResource(pe, resources, data, 1, 8, 1, new byte[] { 4, 5 });
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void LegacyInterleavedImportedResourcesReachPe()
        {
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "Only.nanoresources");
                WriteNanoResources(path, new[]
                {
                    (Id: (short)4, Kind: (byte)4, Data: new byte[] { 1, 2, 3 }),
                    (Id: (short)8, Kind: (byte)3, Data: Encoding.UTF8.GetBytes("legacy\0"))
                }, interleaved: true);

                var assembly = TestObjectHelper.GetTestNFAppAssemblyDefinitionWithLoadHints();
                assembly.MainModule.Resources.Clear();
                var builder = new nanoAssemblyBuilder(assembly, false);
                builder.TablesContext.ImportedResourceFiles.Add(nanoResourcesTable.ReadImportedResourceFile(path));
                using (var initial = new MemoryStream())
                using (var writer = new BinaryWriter(initial))
                {
                    builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer));
                }
                builder.Minimize();
                using (var final = new MemoryStream())
                using (var writer = new BinaryWriter(final))
                {
                    builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer));
                    byte[] pe = final.ToArray();
                    int resources = (int)BitConverter.ToUInt32(pe, 36 + 11 * 4);
                    int data = (int)BitConverter.ToUInt32(pe, 36 + 12 * 4);
                    int strings = (int)BitConverter.ToUInt32(pe, 36 + 13 * 4);
                    int files = (int)BitConverter.ToUInt32(pe, 36 + 16 * 4);
                    AssertFile(pe, files, strings, "Only.nanoresources", 2, 0);
                    AssertResource(pe, resources, data, 0, 4, 4, new byte[] { 1, 2, 3 });
                    AssertResource(pe, resources, data, 1, 8, 3, Encoding.UTF8.GetBytes("legacy\0"));
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void ImportedResourcesSurviveMinimizeAndRemainGroupedInPe()
        {
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string first = Path.Combine(directory, "First.nanoresources");
                string second = Path.Combine(directory, "Second.nanoresources");
                string overlap = Path.Combine(directory, "Legacy.nanoresources");
                WriteNanoResources(first, new[]
                {
                    (Id: (short)25, Kind: (byte)2, Data: new byte[] { 9, 8, 7 }),
                    (Id: (short)-5, Kind: (byte)3, Data: new byte[] { 65, 0 }),
                    (Id: (short)10, Kind: (byte)1, Data: new byte[] { 1, 2, 3, 4, 5 })
                });
                WriteNanoResources(second, new[]
                {
                    (Id: (short)-5, Kind: (byte)4, Data: new byte[] { 6, 7 })
                });
                WriteNanoResources(overlap, new[]
                {
                    (Id: (short)123, Kind: (byte)4, Data: new byte[] { 99 })
                });

                var assembly = TestObjectHelper.GetTestNFAppAssemblyDefinitionWithLoadHints();
                assembly.MainModule.Resources.Clear();
                using (var stream = new MemoryStream())
                {
                    using (var resourceWriter = new ResourceWriter(stream))
                    {
                        resourceWriter.AddResource("Legacy", "legacy");
                        resourceWriter.Generate();
                        assembly.MainModule.Resources.Add(new EmbeddedResource(
                            "Legacy.resources", ManifestResourceAttributes.Private, stream.ToArray()));
                    }
                }

                var builder = new nanoAssemblyBuilder(assembly, false);
                builder.TablesContext.ImportedResourceFiles.Add(nanoResourcesTable.ReadImportedResourceFile(overlap));
                builder.TablesContext.ImportedResourceFiles.Add(nanoResourcesTable.ReadImportedResourceFile(first));
                builder.TablesContext.ImportedResourceFiles.Add(nanoResourcesTable.ReadImportedResourceFile(second));
                using (var initial = new MemoryStream())
                using (var writer = new BinaryWriter(initial))
                {
                    builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer));
                }
                builder.Minimize();

                byte[] pe;
                using (var final = new MemoryStream())
                using (var writer = new BinaryWriter(final))
                {
                    builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer));
                    pe = final.ToArray();
                }

                int resources = (int)BitConverter.ToUInt32(pe, 36 + 11 * 4);
                int data = (int)BitConverter.ToUInt32(pe, 36 + 12 * 4);
                int strings = (int)BitConverter.ToUInt32(pe, 36 + 13 * 4);
                int files = (int)BitConverter.ToUInt32(pe, 36 + 16 * 4);
                int filesEnd = (int)BitConverter.ToUInt32(pe, 36 + 17 * 4) - pe[108 + 16];
                Assert.AreEqual(3 * 24, filesEnd - files);
                AssertFile(pe, files, strings, "Legacy.nanoresources", 1, 0);
                AssertFile(pe, files + 24, strings, "First.nanoresources", 3, 1);
                AssertFile(pe, files + 48, strings, "Second.nanoresources", 1, 4);
                AssertResource(pe, resources, data, 0, 4672, 3, Encoding.UTF8.GetBytes("legacy\0"));
                AssertResource(pe, resources, data, 1, -5, 3, new byte[] { 65, 0 });
                AssertResource(pe, resources, data, 2, 10, 1, new byte[] { 1, 2, 3, 4, 5 });
                AssertResource(pe, resources, data, 3, 25, 2, new byte[] { 9, 8, 7 });
                AssertResource(pe, resources, data, 4, -5, 4, new byte[] { 6, 7 });
                Assert.AreEqual((short)0x7fff, BitConverter.ToInt16(pe, resources + 5 * 8));
                Assert.AreEqual((byte)0, pe[resources + 5 * 8 + 2]);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void InvalidImportedResourcesFailExplicitly()
        {
            string path = Path.GetTempFileName();
            try
            {
                Assert.ThrowsExactly<InvalidDataException>(() => nanoResourcesTable.ReadImportedResourceFile(path));
                WriteNanoResources(path, new[] { (Id: (short)1, Kind: (byte)4, Data: new byte[] { 1, 2 }) });
                byte[] valid = File.ReadAllBytes(path);
                byte[] invalid = (byte[])valid.Clone();
                invalid[22] = 9;
                File.WriteAllBytes(path, invalid);
                Assert.ThrowsExactly<InvalidDataException>(() => nanoResourcesTable.ReadImportedResourceFile(path));
                File.WriteAllBytes(path, valid.Take(valid.Length - 1).ToArray());
                Assert.ThrowsExactly<InvalidDataException>(() => nanoResourcesTable.ReadImportedResourceFile(path));
                WriteNanoResources(path, new[]
                {
                    (Id: (short)1, Kind: (byte)3, Data: new byte[] { 0 }),
                    (Id: (short)1, Kind: (byte)4, Data: new byte[] { 1 })
                });
                Assert.ThrowsExactly<InvalidDataException>(() => nanoResourcesTable.ReadImportedResourceFile(path));
                WriteNanoResources(path, new[]
                {
                    (Id: (short)1, Kind: (byte)3, Data: new byte[] { 0 }),
                    (Id: (short)1, Kind: (byte)4, Data: new byte[] { 1 })
                }, interleaved: true);
                Assert.ThrowsExactly<InvalidDataException>(() => nanoResourcesTable.ReadImportedResourceFile(path));
                valid = File.ReadAllBytes(path);
                File.WriteAllBytes(path, valid.Take(valid.Length - 1).ToArray());
                Assert.ThrowsExactly<InvalidDataException>(() => nanoResourcesTable.ReadImportedResourceFile(path));
            }
            finally
            {
                File.Delete(path);
            }
            Assert.ThrowsExactly<FileNotFoundException>(() => nanoResourcesTable.ReadImportedResourceFile(path));
        }

        [TestMethod]
        public void AmbiguousImportedResourceLayoutsFailExplicitly()
        {
            string path = Path.GetTempFileName();
            try
            {
                WriteNanoResources(path, new[]
                {
                    (Id: (short)1, Kind: (byte)4, Data: new byte[] { 3, 0, 4, 0, 8, 0, 0, 0 }),
                    (Id: (short)2, Kind: (byte)4, Data: new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 })
                });
                Assert.ThrowsExactly<InvalidDataException>(() => nanoResourcesTable.ReadImportedResourceFile(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static byte[] WriteLegacyResourcesAssembly(string importedPath)
        {
            var assembly = TestObjectHelper.GetTestNFAppAssemblyDefinitionWithLoadHints();
            assembly.MainModule.Resources.Clear();
            using (var stream = new MemoryStream())
            {
                using (var resourceWriter = new ResourceWriter(stream))
                {
                    resourceWriter.AddResource("Greeting", "legacy text");
                    resourceWriter.AddResource("Payload", new byte[] { 17, 34, 51, 68, 85 });
                    resourceWriter.AddResource("Picture", TestObjectHelper.GetResourceStreamContent("bmp.bmp"));
                    resourceWriter.Generate();
                    assembly.MainModule.Resources.Add(new EmbeddedResource(
                        "Legacy.resources", ManifestResourceAttributes.Private, stream.ToArray()));
                }
            }

            var builder = new nanoAssemblyBuilder(assembly, false);
            if (importedPath != null)
            {
                builder.TablesContext.ImportedResourceFiles.Add(nanoResourcesTable.ReadImportedResourceFile(importedPath));
            }
            using (var initial = new MemoryStream())
            using (var writer = new BinaryWriter(initial))
            {
                builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer));
            }
            builder.Minimize();
            using (var final = new MemoryStream())
            using (var writer = new BinaryWriter(final))
            {
                builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(writer));
                return final.ToArray();
            }
        }

        private static void WriteNanoResources(string path, (short Id, byte Kind, byte[] Data)[] records, bool interleaved = false)
        {
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(0xf995b0a8u);
                writer.Write(2u);
                writer.Write(20u);
                writer.Write(8u);
                writer.Write((uint)records.Length);
                foreach (var record in records)
                {
                    writer.Write(record.Id);
                    writer.Write(record.Kind);
                    writer.Write((byte)0);
                    writer.Write((uint)record.Data.Length);
                    if (interleaved)
                    {
                        writer.Write(record.Data);
                    }
                }
                if (!interleaved)
                {
                    foreach (var record in records)
                    {
                        writer.Write(record.Data);
                    }
                }
            }
        }

        private static void AssertFile(byte[] pe, int offset, int strings, string name, uint count, uint index)
        {
            Assert.AreEqual(count, BitConverter.ToUInt32(pe, offset + 12));
            Assert.AreEqual(index, BitConverter.ToUInt32(pe, offset + 20));
            int nameOffset = strings + BitConverter.ToUInt16(pe, offset + 16);
            int nameEnd = Array.IndexOf(pe, (byte)0, nameOffset);
            Assert.AreEqual(name, Encoding.UTF8.GetString(pe, nameOffset, nameEnd - nameOffset));
        }

        private static void AssertResource(byte[] pe, int resources, int data, int index, short id, byte kind, byte[] expected)
        {
            int record = resources + index * 8;
            Assert.AreEqual(id, BitConverter.ToInt16(pe, record));
            Assert.AreEqual(kind, pe[record + 2]);
            int offset = (int)BitConverter.ToUInt32(pe, record + 4);
            int nextOffset = (int)BitConverter.ToUInt32(pe, record + 12);
            int length = nextOffset - offset - pe[record + 11];
            Assert.AreEqual(expected.Length, length);
            CollectionAssert.AreEqual(expected, pe.Skip(data + offset).Take(length).ToArray());
            if (kind == 1 || kind == 2)
            {
                Assert.AreEqual(0, offset % 4);
            }
        }

        private static nanoAssemblyBuilder WriteAssembly(Stream stream)
        {
            var builder = new nanoAssemblyBuilder(TestObjectHelper.GetTestNFAppAssemblyDefinitionWithLoadHints(), false);
            using (var binaryWriter = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            {
                builder.Write(nanoBinaryWriter.CreateLittleEndianBinaryWriter(binaryWriter));
            }

            return builder;
        }

        private sealed class PartialReadStream : MemoryStream
        {
            private readonly int _maxReadSize;
            private int _remainingBytes;

            public PartialReadStream(int maxReadSize, int remainingBytes = int.MaxValue)
            {
                _maxReadSize = maxReadSize;
                _remainingBytes = remainingBytes;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int bytesRead = base.Read(buffer, offset, Math.Min(count, Math.Min(_maxReadSize, _remainingBytes)));
                _remainingBytes -= bytesRead;
                return bytesRead;
            }
        }
    }
}
