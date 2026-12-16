using System.Buffers.Binary;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Infrastructure;

namespace NeoXtractor.Core.Formats;

/// <summary>Restart from the outermost wrapper after each successful step.</summary>
internal static class PayloadPipeline
{
    private const int MaxLayers = 32;

    public static void Unwrap(ArchiveEntry entry, string context,
        Func<ArchiveEntry, string, bool>? beforeCompression = null,
        Func<ArchiveEntry, string, bool>? afterCompression = null)
    {
        // Most entries have no wrappers. Allocate cycle tracking only on the second pass.
        var first = Signature(entry.Data);
        HashSet<(int, UInt128)>? seen = null;
        for (var layer = 0; layer < MaxLayers; layer++)
        {
            if (layer > 0 && !(seen ??= [first]).Add(Signature(entry.Data)))
            {
                Log.Debug($"Nested payload unwrap stopped on repeated signature: {context} len={entry.Data.Length}");
                break;
            }

            var stripped = Decompression.StripNoneWrapper(entry.Data);
            if (!ReferenceEquals(stripped, entry.Data))
            {
                entry.Data = stripped;
                entry.UnwrapLayers.Add("NONE");
                continue;
            }

            if (beforeCompression?.Invoke(entry, context) == true)
            {
                if (entry.DataReleased)
                {
                    return;
                }
                continue;
            }

            if (Decompression.CheckLz4Like(entry.Data))
            {
                byte[] unpacked;
                try
                {
                    unpacked = Decompression.UnpackLz4Like(entry.Data);
                }
                catch (Exception exc) when (exc is not OperationCanceledException and not OutOfMemoryException)
                {
                    Log.Warning($"LZ4-like unpack failed for {context}: {exc.Message}");
                    break;
                }
                if (unpacked.Length > 0 && !unpacked.AsSpan().SequenceEqual(entry.Data))
                {
                    entry.Data = unpacked;
                    entry.UnwrapLayers.Add("LZ4_LIKE");
                    continue;
                }
            }

            if (Decompression.CheckRotor(entry.Data))
            {
                byte[] unpacked;
                try
                {
                    unpacked = Decompression.UnpackRotor(entry.Data);
                }
                catch (Exception exc) when (exc is not OperationCanceledException and not OutOfMemoryException)
                {
                    Decompression.LogRotorFailure(context, exc);
                    break;
                }
                entry.DataFlags |= ArchiveEntryDataFlags.RotorPacked;
                entry.Data = unpacked;
                entry.UnwrapLayers.Add("ROTOR");
                continue;
            }

            if (Decompression.CheckNxs3(entry.Data))
            {
                entry.DataFlags |= ArchiveEntryDataFlags.Nxs3Packed;
                entry.Data = Decompression.UnpackNxs3(entry.Data);
                entry.UnwrapLayers.Add("NXS3");
                continue;
            }

            if (afterCompression?.Invoke(entry, context) != true)
            {
                break;
            }
        }
    }

    public static void ProcessFormat(ArchiveEntry entry)
    {
        var source = entry.Data;
        if (!Detection.IsBinary(source))
        {
            entry.DataFlags |= ArchiveEntryDataFlags.Text;
        }

        entry.SourceExtension = Detection.GetExt(source, entry.DataFlags);
        if (FormatRegistry.ProcessEntryWithProcessors(entry) && !Detection.IsBinary(entry.Data))
        {
            entry.DataFlags |= ArchiveEntryDataFlags.Text;
        }

        entry.Extension = ReferenceEquals(source, entry.Data)
            ? entry.SourceExtension
            : Detection.GetExt(entry.Data, entry.DataFlags);
        entry.Category = Detection.GetFileCategory(entry.Extension);
    }

    private static (int, UInt128) Signature(ReadOnlySpan<byte> data)
    {
        Span<byte> prefix = stackalloc byte[16];
        prefix.Clear();
        data[..Math.Min(prefix.Length, data.Length)].CopyTo(prefix);
        return (data.Length, BinaryPrimitives.ReadUInt128LittleEndian(prefix));
    }
}
