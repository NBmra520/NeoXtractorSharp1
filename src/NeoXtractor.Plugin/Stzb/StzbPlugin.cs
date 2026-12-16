using NeoXtractor.Core;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Npk;
using NeoXtractor.Core.Plugins;

namespace NeoXtractor.Plugin.Stzb;

public sealed class StzbPlugin : GamePlugin, INpkExtensionFactory, ILooseFileDecoder
{
    public StzbPlugin()
    {
        RegisterCapability<INpkExtensionFactory>(this);
        RegisterCapability<ILooseFileDecoder>(this);
        RegisterCapability<IMeshParser>(new StzbMeshParser());
    }

    public override string GameId => "stzb";
    public override string DisplayName => "Infinite Borders";

    public override GameConfig CreateConfig() => new() { Name = DisplayName, GameId = GameId };

    public INpkExtension Create(string filePath) => new StzbPackage(StzbPaths.Load(filePath));

    public bool CanDecodeConcurrently => true;

    public bool CanOpenFile(ReadOnlySpan<byte> magic) => magic.StartsWith("MZ"u8);

    public LooseFileResult? Decode(string relativePath, byte[] source)
    {
        var assembly = StzbAssembly.Decode(source);
        return assembly is null ? null : new LooseFileResult(assembly.Image, "dll", ArchiveEntryDataFlags.None, ["STZB-PE"]);
    }
}

internal sealed class StzbPackage(IReadOnlyDictionary<uint, string> paths) : INpkExtension
{
    public string? FindEntryPath(ulong signature) =>
        signature <= uint.MaxValue ? paths.GetValueOrDefault((uint)signature) : null;

    public NpkPayloadLayer? UnwrapPayload(ulong signature, string entryPath, byte[] data, string? configuredPath = null)
    {
        if (StzbAssembly.Decode(data) is { } assembly)
        {
            return new NpkPayloadLayer("STZB-PE", assembly.Image, configuredPath ?? assembly.Filename)
            {
                IsDecodedView = true
            };
        }

        if (data.AsSpan().StartsWith("AUTO_COMMIT_CSHARP_ASSEMBLY_"u8))
        {
            return new NpkPayloadLayer("STZB-Version", data, entryPath + ".txt");
        }
        if (data.AsSpan().StartsWith("{\n  \"Assemblies\":"u8))
        {
            return new NpkPayloadLayer("STZB-Manifest", data, entryPath + ".json");
        }

        return null;
    }
}
