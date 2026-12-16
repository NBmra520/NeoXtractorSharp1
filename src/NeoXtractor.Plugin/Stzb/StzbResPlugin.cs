using System.Text.Unicode;
using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Plugin.Stzb;

public sealed class StzbResPlugin : GamePlugin, IFolderArchiveProvider
{
    public StzbResPlugin()
    {
        RegisterCapability<IFolderArchiveProvider>(this);
        RegisterCapability<IMeshParser>(new StzbMeshParser());
    }

    public override string GameId => "stzb_res";
    public override string DisplayName => "Infinite Borders - Res";

    public override GameConfig CreateConfig() => new() { Name = DisplayName, GameId = GameId };

    public IArchiveReader OpenFolder(string path) =>
        new FolderArchiveReader(path, new StzbResDecoder(), DisplayName);
}

internal sealed class StzbResDecoder : ILooseFileDecoder
{
    private static ReadOnlySpan<byte> BlockMask => [0x8E, 0x50, 0x9F, 0xE8, 0x59, 0x67, 0x91, 0xFB];

    public bool CanDecodeConcurrently => true;

    public LooseFileResult? Decode(string relativePath, byte[] source)
    {
        var extension = Path.GetExtension(relativePath).TrimStart('.');
        var isText = extension.Equals("txt", StringComparison.OrdinalIgnoreCase);
        if (source.Length == 0 || HasSignature(source) || (isText && IsText(source)))
        {
            return null;
        }

        var length = isText ? source.Length : Math.Min(source.Length, 16);
        var probe = source.AsSpan(0, length).ToArray();
        Transform(probe, source.Length);
        if (!HasSignature(probe) && !(isText && IsText(probe)))
        {
            return null;
        }

        var decoded = probe;
        if (length != source.Length)
        {
            decoded = (byte[])source.Clone();
            Transform(decoded, source.Length);
        }
        return new LooseFileResult(decoded, extension.Length == 0 ? null : extension,
            ArchiveEntryDataFlags.None, ["STZB-RES"]);
    }

    private static void Transform(Span<byte> data, int fullLength)
    {
        var blockEnd = fullLength & ~7;
        var mask = BlockMask;
        for (var i = 0; i < data.Length; i++)
        {
            data[i] ^= i < blockEnd ? mask[i & 7] : (byte)0xE1;
        }
    }

    private static bool HasSignature(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ||
        bytes.StartsWith<byte>([0xAB, 0x4B, 0x54, 0x58, 0x20, 0x31, 0x31, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A]) ||
        bytes.StartsWith<byte>([0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A]) ||
        (bytes.Length >= 12 && bytes[4..8].SequenceEqual("ftyp"u8));

    private static bool IsText(ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            if (value < 32 && value is not (9 or 10 or 13))
            {
                return false;
            }
        }
        return Utf8.IsValid(data);
    }
}
