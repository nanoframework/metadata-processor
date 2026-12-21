//
// Copyright (c) .NET Foundation and Contributors
// See LICENSE file in the project root for full license information.
//

using System.IO;

namespace nanoFramework.Tools.MetadataProcessor
{
    public static class nanoBuildOutputs
    {
        /// <summary>
        /// Deletes the files written when compiling into <paramref name="peFileName"/>.
        /// </summary>
        public static void Delete(string peFileName)
        {
            foreach (string extension in new[] { "pe", "pdbx", "tmp", "dump.txt" })
            {
                string file = extension == "pe" ? peFileName : Path.ChangeExtension(peFileName, extension);

                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }
}
