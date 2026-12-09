// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Original work from Oleg Rakhmatulin.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Resources;
using Mono.Cecil;

namespace nanoFramework.Tools.MetadataProcessor
{
    /// <summary>
    /// Encapsulates logic for storing embedded resources list and writing
    /// this collected list into target assembly in .NET nanoFramework format.
    /// </summary>
    public sealed class nanoResourcesTable : InanoTable
    {
        internal enum ResourceKind : byte
        {
            None = 0x00,
            Bitmap = 0x01,
            Font = 0x02,
            String = 0x03,
            Binary = 0x04
        }

        private const uint FONT_HEADER_MAGIC = 0xf995b0a8;

        internal sealed class ImportedResourceFile
        {
            internal string Name { get; set; }
            internal SortedDictionary<short, Tuple<ResourceKind, byte[]>> Resources { get; } =
                new SortedDictionary<short, Tuple<ResourceKind, byte[]>>();
        }

        internal static ImportedResourceFile ReadImportedResourceFile(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var reader = new BinaryReader(stream))
            {
                if (stream.Length < 20)
                {
                    throw new InvalidDataException($"Invalid nanoresources header in '{path}'.");
                }

                uint magic = reader.ReadUInt32();
                uint version = reader.ReadUInt32();
                uint headerSize = reader.ReadUInt32();
                uint recordSize = reader.ReadUInt32();
                uint count = reader.ReadUInt32();
                ulong dataOffset = (ulong)headerSize + (ulong)recordSize * count;
                if (magic != FONT_HEADER_MAGIC || version != 2 || headerSize < 20 ||
                    recordSize < 8 || count == 0 || count > 65534 || dataOffset > (ulong)stream.Length)
                {
                    throw new InvalidDataException($"Invalid nanoresources header in '{path}'.");
                }

                // SDK files use a header table; legacy VS generators interleave headers and payloads.
                ImportedResourceFile headerTable = ReadImportedResources(reader, path, headerSize, recordSize, count, true);
                ImportedResourceFile interleaved = ReadImportedResources(reader, path, headerSize, recordSize, count, false);
                if (headerTable != null && interleaved != null &&
                    !headerTable.Resources.All(entry =>
                        interleaved.Resources.TryGetValue(entry.Key, out var other) &&
                        entry.Value.Item1 == other.Item1 && entry.Value.Item2.SequenceEqual(other.Item2)))
                {
                    throw new InvalidDataException($"Ambiguous nanoresources layout in '{path}'.");
                }

                ImportedResourceFile result = headerTable ?? interleaved;
                if (result == null)
                {
                    throw new InvalidDataException($"Invalid resource records in '{path}'.");
                }

                return result;
            }
        }

        private static ImportedResourceFile ReadImportedResources(
            BinaryReader reader,
            string path,
            uint headerSize,
            uint recordSize,
            uint count,
            bool headersFirst)
        {
            var stream = reader.BaseStream;
            var result = new ImportedResourceFile { Name = Path.GetFileName(path) };
            long payloadOffset = headersFirst ? (long)headerSize + (long)recordSize * count : headerSize;
            for (uint i = 0; i < count; i++)
            {
                long recordOffset = headersFirst ? (long)headerSize + (long)recordSize * i : payloadOffset;
                if (recordOffset > stream.Length - recordSize)
                {
                    return null;
                }
                stream.Position = recordOffset;
                short id = reader.ReadInt16();
                var kind = (ResourceKind)reader.ReadByte();
                reader.ReadByte();
                uint size = reader.ReadUInt32();
                if (!headersFirst)
                {
                    payloadOffset = recordOffset + recordSize;
                }
                if (kind < ResourceKind.Bitmap || kind > ResourceKind.Binary ||
                    size > int.MaxValue || size > stream.Length - payloadOffset ||
                    result.Resources.ContainsKey(id))
                {
                    return null;
                }

                stream.Position = payloadOffset;
                byte[] data = reader.ReadBytes((int)size);
                payloadOffset += size;
                result.Resources.Add(id, Tuple.Create(kind, data));
            }

            return payloadOffset == stream.Length ? result : null;
        }

        /// <summary>
        /// Original list of resouces in Mono.Cecil format.
        /// </summary>
        private readonly IEnumerable<Resource> _resources;

        /// <summary>
        /// Assembly tables context - contains all tables used for building target assembly.
        /// </summary>
        private readonly nanoTablesContext _context;

        public NanoClrTable TableIndex => NanoClrTable.TBL_Resources;

        /// <summary>
        /// Creates new instance of <see cref="nanoResourcesTable"/> object.
        /// </summary>
        /// <param name="resources">Original list of resouces in Mono.Cecil format.</param>
        /// <param name="context">
        /// Assembly tables context - contains all tables used for building target assembly.
        /// </param>
        public nanoResourcesTable(
            IEnumerable<Resource> resources,
            nanoTablesContext context)
        {
            _resources = resources.ToList();
            _context = context;
        }

        /// <inheritdoc/>
        public void Write(
            nanoBinaryWriter writer)
        {
            var orderedResources = new SortedDictionary<short, Tuple<ResourceKind, byte[]>>();
            var embeddedNames = new HashSet<string>(
                _resources.OfType<EmbeddedResource>().Select(item => Path.ChangeExtension(item.Name, ".nanoresources")),
                StringComparer.Ordinal);
            // Embedded resources retain precedence for legacy VS projects.
            var importedFiles = _context.ImportedResourceFiles.Where(file => !embeddedNames.Contains(file.Name)).ToList();
            bool groupByFile = importedFiles.Count != 0;
            uint resourceIndex = 0;
            var fileNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in _resources.OfType<EmbeddedResource>())
            {
                var count = 0U;
                using (var reader = new ResourceReader(item.GetResourceStream()))
                {
                    foreach (DictionaryEntry resource in reader)
                    {
                        string resourceType;
                        byte[] resourceData;
                        var resourceName = resource.Key.ToString();

                        reader.GetResourceData(resourceName, out resourceType, out resourceData);

                        var kind = GetResourceKind(resourceType, resourceData);

                        if (kind == ResourceKind.Bitmap)
                        {
                            // Bitmaps at this stage are byte arrays with a 4 byte length prefix
                            using (var stream = new MemoryStream(resourceData.Length))
                            {
                                byte[] subset = new byte[resourceData.Length - 4];
                                Array.Copy(resourceData, 4, subset, 0, subset.Length);
                                MemoryStream ms = new MemoryStream(subset);

                                Bitmap recreatedBitmap = new Bitmap(ms);

                                var bitmapProcessor = new nanoBitmapProcessor(recreatedBitmap);
                                bitmapProcessor.Process(writer.GetMemoryBasedClone(stream));
                                resourceData = stream.ToArray();
                            }
                        }

                        orderedResources.Add(GenerateIdFromResourceName(resourceName),
                            new Tuple<ResourceKind, byte[]>(kind, resourceData));

                        ++count;
                    }
                }

                if (groupByFile)
                {
                    string name = Path.ChangeExtension(item.Name, ".nanoresources");
                    if (!fileNames.Add(name))
                    {
                        throw new InvalidDataException($"Duplicate resource file name '{name}'.");
                    }
                    if (count > 65534 - resourceIndex)
                    {
                        throw new InvalidDataException("Too many resources for the nanoCLR resource table.");
                    }
                    _context.ResourceFileTable.AddResourceFile(name, count, resourceIndex);
                    WriteResources(writer, orderedResources, false);
                    resourceIndex += count;
                    orderedResources.Clear();
                }
                else
                {
                    _context.ResourceFileTable.AddResourceFile(item, count);
                }
            }

            if (groupByFile)
            {
                foreach (var file in importedFiles)
                {
                    if (!fileNames.Add(file.Name))
                    {
                        throw new InvalidDataException($"Duplicate resource file name '{file.Name}'.");
                    }
                    if (file.Resources.Count > 65534 - resourceIndex)
                    {
                        throw new InvalidDataException("Too many resources for the nanoCLR resource table.");
                    }
                    _context.ResourceFileTable.AddResourceFile(file.Name, (uint)file.Resources.Count, resourceIndex);
                    WriteResources(writer, file.Resources, true);
                    resourceIndex += (uint)file.Resources.Count;
                }
            }
            else
            {
                WriteResources(writer, orderedResources, false);
                resourceIndex = (uint)orderedResources.Count;
            }

            if (resourceIndex != 0)
            {
                writer.WriteInt16(0x7FFF);
                writer.WriteByte((byte)ResourceKind.None);
                writer.WriteByte(0x00);
                writer.WriteInt32(_context.ResourceDataTable.CurrentOffset);
            }
        }

        private void WriteResources(
            nanoBinaryWriter writer,
            SortedDictionary<short, Tuple<ResourceKind, byte[]>> orderedResources,
            bool precompiled)
        {
            foreach (var item in orderedResources)
            {
                var kind = item.Value.Item1;
                var bytes = item.Value.Item2;

                var padding = 0;
                if (precompiled)
                {
                    if (kind == ResourceKind.Bitmap || kind == ResourceKind.Font)
                    {
                        padding = _context.ResourceDataTable.AlignToWord();
                    }
                }
                else switch (kind)
                {
                    case ResourceKind.String:
                        var stringLength = (int)bytes[0];
                        if (stringLength < 0x7F)
                        {
                            bytes = bytes.Skip(1).Concat(Enumerable.Repeat((byte)0, 1)).ToArray();
                        }
                        else
                        {
                            bytes = bytes.Skip(2).Concat(Enumerable.Repeat((byte)0, 1)).ToArray();
                        }
                        break;
                    case ResourceKind.Bitmap:
                        padding = _context.ResourceDataTable.AlignToWord();
                        break;
                    case ResourceKind.Binary:
                        bytes = bytes.Skip(4).ToArray();
                        break;
                    case ResourceKind.Font:
                        padding = _context.ResourceDataTable.AlignToWord();
                        bytes = bytes.Skip(32).ToArray(); // File size + resource header size
                        break;
                }

                // Pre-process font data (swap endiannes if needed).
                if (!precompiled && kind == ResourceKind.Font)
                {
                    using (var stream = new MemoryStream(bytes.Length))
                    {
                        var fontProcessor = new nanoFontProcessor(bytes);
                        fontProcessor.Process(writer.GetMemoryBasedClone(stream));
                        bytes = stream.ToArray();
                    }
                }

                writer.WriteInt16(item.Key);
                writer.WriteByte((byte)kind);
                writer.WriteByte((byte)padding);
                writer.WriteInt32(_context.ResourceDataTable.CurrentOffset);

                _context.ResourceDataTable.AddResourceData(bytes);
            }

        }

        private static ResourceKind GetResourceKind(
            string resourceType,
            byte[] resourceData)
        {
            if (resourceType.EndsWith(".String"))
            {
                return ResourceKind.String;
            }

            // Check if the data is a bitmap, failure just means it is not.
            // First 4 bytes of the resource data is the length
            byte[] subset = new byte[resourceData.Length - 4];
            Array.Copy(resourceData, 4, subset, 0, subset.Length);
            MemoryStream ms = new MemoryStream(subset);

            try
            {
                // Check for supported bitmap type
                Image img = Image.FromStream(ms);
                if (Guid.Equals(img.RawFormat, ImageFormat.Bmp))
                {
                    return ResourceKind.Bitmap;
                }
                else if (Guid.Equals(img.RawFormat, ImageFormat.Jpeg))
                {
                    return ResourceKind.Bitmap;
                }
                else if (Guid.Equals(img.RawFormat, ImageFormat.Gif))
                {
                    return ResourceKind.Bitmap;
                }
                else if (Guid.Equals(img.RawFormat, ImageFormat.Icon)
                      || Guid.Equals(img.RawFormat, ImageFormat.Emf)
                      || Guid.Equals(img.RawFormat, ImageFormat.Exif)
                      || Guid.Equals(img.RawFormat, ImageFormat.MemoryBmp)
                      || Guid.Equals(img.RawFormat, ImageFormat.Png)
                      || Guid.Equals(img.RawFormat, ImageFormat.Tiff)
                      || Guid.Equals(img.RawFormat, ImageFormat.Wmf))
                {
                    // Any future support for other image types to be handled here
                    // Currently, fall through and pass data as a byte array
                }
            }
            catch
            {
                // Not an error
                // The data is not an image, fall through and treat as a binary array
            }

            // None of the above, assume binary
            using (var stream = new MemoryStream(resourceData))
            using (var reader = new BinaryReader(stream))
            {
                var size = reader.ReadUInt32();
                return (size > 4 && reader.ReadUInt32() == FONT_HEADER_MAGIC
                    ? ResourceKind.Font
                    : ResourceKind.Binary);
            }
        }

        private static short GenerateIdFromResourceName(
            string value)
        {
            var hash1 = (5381 << 16) + 5381;
            var hash2 = hash1;

            for (var i = 0; i < value.Length; ++i)
            {
                var c = value[i];
                if (i % 2 == 0)
                {
                    hash1 = ((hash1 << 5) + hash1) ^ c;
                }
                else
                {
                    hash2 = ((hash2 << 5) + hash2) ^ c;
                }
            }

            var hash = hash1 + (hash2 * 1566083941);

            return (short)((short)(hash >> 16) ^ (short)hash);
        }

    }
}
