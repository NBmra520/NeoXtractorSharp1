namespace NeoXtractor.Core.Npk;

/// <summary>Creates a package-local extension only for an explicitly selected game.</summary>
public interface INpkExtensionFactory
{
    INpkExtension Create(string filePath);
}

/// <summary>Game-specific NPK index and payload decoding.</summary>
public interface INpkExtension
{
    byte[]? TryDecryptIndex(uint mode, ReadOnlySpan<byte> data, Func<byte[], bool> validate) => null;

    string? FindEntryPath(ulong signature) => null;

    IReadOnlyDictionary<string, string>? BuildEntryPathIndex(IReadOnlyList<string> paths) => null;

    NpkPayloadLayer? UnwrapPayload(ulong signature, string entryPath, byte[] data, string? configuredPath = null) => null;
}

/// <summary>The result of recognizing a game-specific payload wrapper.</summary>
public sealed record NpkPayloadLayer(string Name, byte[] Data, string? OutputFilename = null, bool IsEncrypted = false)
{
    /// <summary>A final decoded view bypasses format detection and retains the input for raw export.</summary>
    public bool IsDecodedView { get; init; }
}
