using System.Buffers.Binary;
using System.Text;

namespace PH.RomTools.Nds;

public readonly record struct FatEntry(uint StartOffset, uint EndOffset)
{
    public uint Size => EndOffset >= StartOffset ? EndOffset - StartOffset : 0;
}

public sealed class NitroFile
{
    public required ushort FileId { get; init; }
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required uint RomOffset { get; init; }
    public required uint Size { get; init; }
}

public sealed class NitroDirectory
{
    public required ushort DirectoryId { get; init; }
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required ushort ParentDirectoryId { get; init; }
    public List<NitroDirectory> SubDirectories { get; } = new();
    public List<NitroFile> Files { get; } = new();

    public int TotalFileCount => Files.Count + SubDirectories.Sum(d => d.TotalFileCount);
    public int TotalDirectoryCount => SubDirectories.Count + SubDirectories.Sum(d => d.TotalDirectoryCount);
    public long TotalFileBytes => Files.Sum(f => (long)f.Size) + SubDirectories.Sum(d => d.TotalFileBytes);
}

/// <summary>
/// Parses the Nintendo DS File Allocation Table (FAT) and File Name Table (FNT) into a browsable NitroFS tree.
/// </summary>
public sealed class NitroFs
{
    public const ushort RootDirectoryId = 0xF000;

    public IReadOnlyList<FatEntry> FatEntries { get; }
    public NitroDirectory Root { get; }
    public IReadOnlyDictionary<string, NitroFile> FilesByPath { get; }
    public IReadOnlyDictionary<string, NitroDirectory> DirectoriesByPath { get; }
    public IReadOnlyDictionary<ushort, NitroFile> FilesById { get; }

    private NitroFs(
        IReadOnlyList<FatEntry> fatEntries,
        NitroDirectory root,
        Dictionary<string, NitroFile> filesByPath,
        Dictionary<string, NitroDirectory> directoriesByPath,
        Dictionary<ushort, NitroFile> filesById)
    {
        FatEntries = fatEntries;
        Root = root;
        FilesByPath = filesByPath;
        DirectoriesByPath = directoriesByPath;
        FilesById = filesById;
    }

    public static NitroFs Parse(ReadOnlySpan<byte> rom, NdsHeader header)
    {
        FatEntry[] fatEntries = ParseFat(rom, header.FatOffset, header.FatSize);
        ReadOnlySpan<byte> fnt = rom.Slice(checked((int)header.FntOffset), checked((int)header.FntSize));

        if (fnt.Length < 8)
        {
            throw new InvalidDataException($"FNT size ({fnt.Length} bytes) is too small.");
        }

        ushort totalDirectories = BinaryPrimitives.ReadUInt16LittleEndian(fnt.Slice(6, 2));
        if (totalDirectories == 0 || totalDirectories * 8 > fnt.Length)
        {
            throw new InvalidDataException(
                $"Invalid FNT directory count {totalDirectories} for FNT size {fnt.Length}.");
        }

        var rawDirs = new (uint SubTableOffset, ushort FirstFileId, ushort ParentOrCount)[totalDirectories];
        for (int i = 0; i < totalDirectories; i++)
        {
            int pos = i * 8;
            rawDirs[i] = (
                BinaryPrimitives.ReadUInt32LittleEndian(fnt.Slice(pos, 4)),
                BinaryPrimitives.ReadUInt16LittleEndian(fnt.Slice(pos + 4, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(fnt.Slice(pos + 6, 2)));
        }

        var filesByPath = new Dictionary<string, NitroFile>(StringComparer.OrdinalIgnoreCase);
        var dirsByPath = new Dictionary<string, NitroDirectory>(StringComparer.OrdinalIgnoreCase);
        var filesById = new Dictionary<ushort, NitroFile>();

        var root = new NitroDirectory
        {
            DirectoryId = RootDirectoryId,
            Name = "/",
            FullPath = "/",
            ParentDirectoryId = RootDirectoryId
        };
        dirsByPath["/"] = root;

        PopulateDirectory(root, fnt, rawDirs, fatEntries, filesByPath, dirsByPath, filesById);

        return new NitroFs(fatEntries, root, filesByPath, dirsByPath, filesById);
    }

    public NitroDirectory? FindDirectory(string path)
    {
        string normalized = NormalizePath(path);
        return DirectoriesByPath.TryGetValue(normalized, out var dir) ? dir : null;
    }

    public NitroFile? FindFile(string path)
    {
        string normalized = NormalizePath(path);
        return FilesByPath.TryGetValue(normalized, out var file) ? file : null;
    }

    public IEnumerable<NitroFile> EnumerateAllFiles()
    {
        return EnumerateFilesRecursive(Root);
    }

    private static IEnumerable<NitroFile> EnumerateFilesRecursive(NitroDirectory dir)
    {
        foreach (var file in dir.Files)
        {
            yield return file;
        }
        foreach (var sub in dir.SubDirectories)
        {
            foreach (var file in EnumerateFilesRecursive(sub))
            {
                yield return file;
            }
        }
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }
        string clean = path.Replace('\\', '/').Trim();
        if (!clean.StartsWith('/'))
        {
            clean = "/" + clean;
        }
        if (clean.Length > 1 && clean.EndsWith('/'))
        {
            clean = clean.TrimEnd('/');
        }
        return clean;
    }

    private static FatEntry[] ParseFat(ReadOnlySpan<byte> rom, uint fatOffset, uint fatSize)
    {
        if (fatSize % 8 != 0)
        {
            throw new InvalidDataException($"FAT size 0x{fatSize:X} is not a multiple of 8 bytes.");
        }

        int count = checked((int)(fatSize / 8));
        var entries = new FatEntry[count];
        ReadOnlySpan<byte> fat = rom.Slice(checked((int)fatOffset), checked((int)fatSize));

        for (int i = 0; i < count; i++)
        {
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(fat.Slice(i * 8, 4));
            uint end = BinaryPrimitives.ReadUInt32LittleEndian(fat.Slice(i * 8 + 4, 4));
            entries[i] = new FatEntry(start, end);
        }

        return entries;
    }

    private static void PopulateDirectory(
        NitroDirectory dir,
        ReadOnlySpan<byte> fnt,
        (uint SubTableOffset, ushort FirstFileId, ushort ParentOrCount)[] rawDirs,
        FatEntry[] fatEntries,
        Dictionary<string, NitroFile> filesByPath,
        Dictionary<string, NitroDirectory> dirsByPath,
        Dictionary<ushort, NitroFile> filesById)
    {
        int dirIndex = dir.DirectoryId - RootDirectoryId;
        if (dirIndex < 0 || dirIndex >= rawDirs.Length)
        {
            throw new InvalidDataException($"Invalid NitroFS directory ID 0x{dir.DirectoryId:X4}.");
        }

        var raw = rawDirs[dirIndex];
        int cursor = checked((int)raw.SubTableOffset);
        ushort currentFileId = raw.FirstFileId;

        while (cursor < fnt.Length)
        {
            byte typeLen = fnt[cursor++];
            if (typeLen == 0)
            {
                break;
            }

            bool isSubDir = (typeLen & 0x80) != 0;
            int nameLen = typeLen & 0x7F;
            string name = Encoding.ASCII.GetString(fnt.Slice(cursor, nameLen));
            cursor += nameLen;

            string fullPath = dir.FullPath == "/" ? $"/{name}" : $"{dir.FullPath}/{name}";

            if (isSubDir)
            {
                ushort subDirId = BinaryPrimitives.ReadUInt16LittleEndian(fnt.Slice(cursor, 2));
                cursor += 2;

                var subDir = new NitroDirectory
                {
                    DirectoryId = subDirId,
                    Name = name,
                    FullPath = fullPath,
                    ParentDirectoryId = dir.DirectoryId
                };

                dir.SubDirectories.Add(subDir);
                dirsByPath[fullPath] = subDir;

                PopulateDirectory(subDir, fnt, rawDirs, fatEntries, filesByPath, dirsByPath, filesById);
            }
            else
            {
                ushort fileId = currentFileId++;
                if (fileId >= fatEntries.Length)
                {
                    throw new InvalidDataException(
                        $"NitroFS file '{fullPath}' references FileId {fileId} outside FAT (count {fatEntries.Length}).");
                }

                FatEntry fat = fatEntries[fileId];
                var file = new NitroFile
                {
                    FileId = fileId,
                    Name = name,
                    FullPath = fullPath,
                    RomOffset = fat.StartOffset,
                    Size = fat.Size
                };

                dir.Files.Add(file);
                filesByPath[fullPath] = file;
                filesById[fileId] = file;
            }
        }
    }
}
