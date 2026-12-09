// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Original work from Oleg Rakhmatulin.

using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace nanoFramework.Tools.MetadataProcessor
{
    /// <summary>
    /// Encapsulates logic for storing resource files definitions list and writing
    /// this collected list into target assembly in .NET nanoFramework format.
    /// </summary>
    public sealed class nanoResourceFileTable : InanoTable
    {
        /// <summary>
        /// Assembly tables context - contains all tables used for building target assembly.
        /// </summary>
        private readonly nanoTablesContext _context;

        /// <summary>
        /// List of resource fiels data for producing correct output records.
        /// </summary>
        private readonly IList<Tuple<ushort, uint, uint?>> _resouces = new List<Tuple<ushort, uint, uint?>>();

        public NanoClrTable TableIndex => NanoClrTable.TBL_ResourcesFiles;

        /// <summary>
        /// Creates new instance of <see cref="nanoResourceFileTable"/> object.
        /// </summary>
        /// <param name="context">
        /// Assembly tables context - contains all tables used for building target assembly.
        /// </param>
        public nanoResourceFileTable(
            nanoTablesContext context)
        {
            _context = context;
        }

        /// <summary>
        /// Adds information about embedded resource file in Mono.Cecil format into list.
        /// </summary>
        /// <param name="item">Embedded resource file information in Mono.Cecil format.</param>
        /// <param name="count">Number of resource items in this resource file.</param>
        public void AddResourceFile(
            EmbeddedResource item,
            uint count)
        {
            var correctFileName = Path.ChangeExtension(item.Name, ".nanoresources");
            var nameStringId = _context.StringTable.GetOrCreateStringId(correctFileName);

            _resouces.Add(new Tuple<ushort, uint, uint?>(nameStringId, count, null));
        }

        internal void AddResourceFile(string name, uint count, uint resourceIndex)
        {
            var nameStringId = _context.StringTable.GetOrCreateStringId(name);
            _resouces.Add(new Tuple<ushort, uint, uint?>(nameStringId, count, resourceIndex));
        }

        /// <inheritdoc/>
        public void Write(
            nanoBinaryWriter writer)
        {
            var offset = 0U;
            foreach (var item in _resouces)
            {
                writer.WriteUInt32(0x02); // Version
                writer.WriteUInt32(0x04); // Size of header
                writer.WriteUInt32(0x08); // Size of resouce header

                writer.WriteUInt32(item.Item2);

                writer.WriteUInt16(item.Item1);
                writer.WriteUInt16(0x0); // paddding

                writer.WriteUInt32(item.Item3 ?? offset);
                offset += 8; // Size of resource table record
            }

        }
    }
}
