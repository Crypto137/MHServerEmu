using MHServerEmu.Core.Extensions;
using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;

namespace MHServerEmu.Core.IO
{
    /// <summary>
    /// Represents a loaded .sip package file.
    /// </summary>
    public class PakFile
    {
        // PAK / GPAK / .sip files are package files that contain compressed game data files.
        // They consist of a header, an entry table, and data for all stored files compressed using the LZ4 algorithm.

        private const uint PakFileHeader = 1196441931;  // KAPG
        private const uint PakFileVersion = 1;

        private readonly string _pakFileName;
        private readonly Dictionary<string, PakEntry> _entries = new();
        private byte[] _data = Array.Empty<byte>();

        public int Count { get => _entries.Count; }
        public uint Hash { get; private set; }

        /// <summary>
        /// Loads a <see cref="PakFile"/> from the specified path.
        /// </summary>
        public PakFile(string pakFileName)
        {
            _pakFileName = pakFileName;
        }

        public override string ToString()
        {
            return $"{Path.GetFileName(_pakFileName)} (0x{Hash:X8})";
        }

        public bool LoadPakFile()
        {
            lock (_entries)
            {
                Clear();

                if (File.Exists(_pakFileName) == false)
                    return false;

                using FileStream stream = File.OpenRead(_pakFileName);
                using BinaryReader reader = new(stream);

                // Read file header
                uint pakFileHeader = reader.ReadUInt32();
                uint pakFileVersion = reader.ReadUInt32();

                if (!Verify.IsTrue(pakFileHeader == PakFileHeader, $"Pak file {_pakFileName} has header {pakFileHeader}, expected {PakFileHeader}."))
                    return false;

                if (!Verify.IsTrue(pakFileVersion == PakFileVersion, $"Pak file {_pakFileName} has version {pakFileVersion}, expected {PakFileVersion}."))
                    return false;

                // Read all entries
                int numEntries = reader.ReadInt32();
                _entries.EnsureCapacity(numEntries);

                // We make use of the fact that entries are in the same order as their compressed data that follows,
                // so we can get the full size of the compressed data section from the last entry.
                PakEntry entry = null;

                for (int i = 0; i < numEntries; i++)
                {
                    ulong fileHash = reader.ReadUInt64();
                    string filePath = reader.ReadFixedString32();
                    int modTime = reader.ReadInt32();
                    int offset = reader.ReadInt32();
                    int compressedSize = reader.ReadInt32();
                    int uncompressedSize = reader.ReadInt32();

                    entry = new(fileHash, filePath, modTime, offset, compressedSize, uncompressedSize);
                    _entries.Add(entry.FilePath, entry);
                }

                // Read and store compressed data as a single buffer we will slice with spans
                int dataSize = entry.Offset + entry.CompressedSize;
                _data = reader.ReadBytes(dataSize);

                // Calculate checksum for validation
                Hash = HashHelper.Crc32File(_pakFileName);

                return true;
            }
        }

        public void Clear()
        {
            lock (_entries)
            {
                _entries.Clear();
                _data = Array.Empty<byte>();
            }
        }

        public bool GetFileModTimeInPak(string filePath, out int modTime)
        {
            lock (_entries)
            {
                if (_entries.TryGetValue(filePath, out PakEntry entry) == false)
                {
                    modTime = 0;
                    return false;
                }

                modTime = entry.ModTime;
                return true;
            }
        }

        /// <summary>
        /// Returns a <see cref="Stream"/> of decompressed data for the file stored at the specified path in this <see cref="PakFile"/>.
        /// </summary>
        public Stream LoadFileDataInPak(string filePath)
        {
            lock (_entries)
            {
                if (!Verify.IsTrue(_entries.TryGetValue(filePath, out PakEntry entry))) return null;

                ReadOnlySpan<byte> compressedData = _data.AsSpan(entry.Offset, entry.CompressedSize);
                byte[] uncompressedData = new byte[entry.UncompressedSize];
                CompressionHelper.LZ4Decode(compressedData, uncompressedData);

                return new MemoryStream(uncompressedData);
            }
        }

        /// <summary>
        /// Returns file paths with the specified prefix contained in this <see cref="PakFile"/>.
        /// </summary>
        public void GetFilesFromPak(string prefix, List<string> filePaths)
        {
            lock (_entries)
            {
                foreach (string filePath in _entries.Keys)
                {
                    if (filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        filePaths.Add(filePath);
                }
            }
        }

        /// <summary>
        /// Metadata for a file contained in a <see cref="PakFile"/>.
        /// </summary>
        private class PakEntry(ulong fileHash, string filePath, int modTime, int offset, int compressedSize, int uncompressedSize)
        {
            public ulong FileHash { get; } = fileHash;
            public string FilePath { get; } = filePath;
            public int ModTime { get; } = modTime;
            public int Offset { get; } = offset;
            public int CompressedSize { get; } = compressedSize;
            public int UncompressedSize { get; } = uncompressedSize;
        }
    }
}
