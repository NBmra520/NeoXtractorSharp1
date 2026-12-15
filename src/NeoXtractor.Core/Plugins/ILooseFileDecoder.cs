namespace NeoXtractor.Core.Plugins;

/// <summary>
/// Decodes one loose file that a game stores outside a package.
/// </summary>
public interface ILooseFileDecoder
{
    /// <summary>
    /// Returns replacement bytes when <paramref name="source"/> is an encoded
    /// loose payload. Returns null when the bytes should be kept as stored.
    /// </summary>
    /// <param name="source">The on-disk file contents.</param>
    /// <returns>Decoded bytes, or null when <paramref name="source"/> is already plain.</returns>
    byte[]? DecodeLoose(ReadOnlySpan<byte> source);
}
