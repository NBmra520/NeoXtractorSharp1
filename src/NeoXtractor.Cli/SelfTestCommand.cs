using System.Text.Json;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio.Wwise;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Hashing;
using NeoXtractor.Core.Images;
using NeoXtractor.Core.Infrastructure;
using NeoXtractor.Core.Npk;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Core.Video.NewBasis;
using NeoXtractor.Core.Wpk;
using NeoXtractor.Core.XmlConverter;

namespace NeoXtractor.Cli;

internal static class SelfTestCommand
{
    /// <summary>
    /// Verifies the C# port against reference vectors generated from the Python core.
    /// </summary>
    public static int Run(Dictionary<string, string> options)
    {
        var passed = 0;
        var failed = 0;
        var textureFailures = new List<(string Name, string Expected, string Actual)>();

        void Check(string name, string expected, string actual)
        {
            if (string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                passed++;
            }
            else
            {
                failed++;
                if (name.StartsWith("texture.", StringComparison.Ordinal))
                {
                    textureFailures.Add((name, expected, actual));
                }
                if (expected.Length > 96 && actual.Length == expected.Length)
                {
                    // Compact diff for byte buffers: report how many bytes differ,
                    // which channels, and the first few differing positions.
                    var diffBytes = 0;
                    var min = byte.MaxValue;
                    var max = 0;
                    var channels = new int[4];
                    var first = new List<string>();
                    for (var i = 0; i < expected.Length / 2; i++)
                    {
                        var e = Convert.FromHexString(expected.Substring(i * 2, 2))[0];
                        var a = Convert.FromHexString(actual.Substring(i * 2, 2))[0];
                        if (e == a)
                        {
                            continue;
                        }
                        diffBytes++;
                        channels[i % 4]++;
                        var delta = Math.Abs(e - a);
                        min = Math.Min(min, (byte)delta);
                        max = Math.Max(max, delta);
                        if (first.Count < 4)
                        {
                            first.Add($"@{i}(ch{i % 4}) {e:X2}->{a:X2}");
                        }
                    }
                    Console.Error.WriteLine(
                        $"FAIL {name}: {diffBytes}/{expected.Length / 2} bytes differ " +
                        $"channels(R,G,B,A)={string.Join(",", channels)} delta={min}..{max} {string.Join(" ", first)}");
                }
                else
                {
                    Console.Error.WriteLine($"FAIL {name}\n  expected: {expected}\n  actual:   {actual}");
                }
            }
        }

        var vectorsPath = options.GetValueOrDefault("vectors")
                          ?? FindVectorsFile();
        if (vectorsPath is null || !File.Exists(vectorsPath))
        {
            // Plugin checks that carry their own inputs still run, so a missing
            // reference file does not hide a loose-cipher regression.
            using var empty = JsonDocument.Parse("{}");
            foreach (var plugin in GamePlugins.Installed)
            {
                plugin.SelfTest?.RunSharedVectors(empty.RootElement, Check);
            }

            if (failed > 0)
            {
                Console.WriteLine($"selftest: {passed} passed, {failed} failed");
                return 1;
            }

            if (passed > 0)
            {
                Console.WriteLine($"selftest built-in: {passed} passed, {failed} failed");
            }

            Console.Error.WriteLine("vectors.json not found; pass --vectors <path>");
            return 2;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(vectorsPath));
        var root = doc.RootElement;
        var directory = Path.GetDirectoryName(Path.GetFullPath(vectorsPath))!;
        RunArchiveVectors(root, Check);
        RunWpkVectors(root, Check);
        RunTextureVectors(directory, Check);
        WriteTextureFailures(directory, textureFailures);
        RunAudioVectors(directory, Check);
        RunExtraVectors(directory, Check);

        Console.WriteLine($"selftest: {passed} passed, {failed} failed");
        return failed > 0 ? 1 : 0;
    }

    private static void RunArchiveVectors(JsonElement root, Action<string, string, string> check)
    {
        foreach (var item in root.GetProperty("mesh_hash").EnumerateArray())
        {
            var text = item.GetProperty("text").GetString()!;
            var expected = item.GetProperty("hash").GetUInt32();
            check($"mesh_hash('{text}')", expected.ToString(), NpkHashV1.MeshHash(text).ToString());
        }

        var rotor = root.GetProperty("rotor");
        var rotorKey = rotor.GetProperty("key").GetString()!;
        var plaintext = Convert.FromHexString(rotor.GetProperty("plaintext").GetString()!);
        var rotorInstance = new Rotor(rotorKey);
        var cipher = rotorInstance.Encrypt(plaintext);
        check("rotor.encrypt", rotor.GetProperty("ciphertext").GetString()!, Convert.ToHexString(cipher));
        check("rotor.decrypt", rotor.GetProperty("decrypted").GetString()!,
            Convert.ToHexString(new Rotor(rotorKey).Decrypt(cipher)));

        var rc4 = root.GetProperty("rc4");
        var rc4Key = System.Text.Encoding.UTF8.GetBytes(rc4.GetProperty("key").GetString()!);
        var rc4Plain = Convert.FromHexString(rc4.GetProperty("plaintext").GetString()!);
        check("arc4", rc4.GetProperty("ciphertext").GetString()!,
            Convert.ToHexString(new Arc4(rc4Key).Decrypt(rc4Plain)));

        var expk = root.GetProperty("expk");
        var expkInput = Convert.FromHexString(expk.GetProperty("input").GetString()!);
        check("expk.decrypt", expk.GetProperty("output").GetString()!,
            Convert.ToHexString(new ExpkKeyGenerator().Decrypt(expkInput)));

        foreach (var plugin in GamePlugins.Installed)
        {
            plugin.SelfTest?.RunSharedVectors(root, check);
        }

        foreach (var item in root.GetProperty("xor").EnumerateArray())
        {
            var flag = new DecryptionType(item.GetProperty("flag").GetUInt16());
            var length = item.GetProperty("file_length").GetUInt32();
            var originalLength = item.GetProperty("file_original_length").GetUInt32();
            var crc = item.GetProperty("crc").GetUInt32();
            var payload = Convert.FromHexString(item.GetProperty("input").GetString()!);
            var expected = item.GetProperty("output").GetString()!;
            var actual = Convert.ToHexString(
                Decryption.DecryptEntry(payload, flag, length, originalLength, crc, item.GetProperty("key").GetUInt32()));
            check($"xor.decrypt(flag={flag.Value}, len={length})", expected, actual);
        }

        foreach (var item in root.GetProperty("detection").EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            var data = Convert.FromHexString(item.GetProperty("data").GetString()!);
            check($"detection.is_binary({name})",
                item.GetProperty("binary").GetBoolean().ToString(),
                Detection.IsBinary(data).ToString());
            if (data.Length > 0)
            {
                var textExt = item.GetProperty("text_ext").GetString();
                var binaryExt = item.GetProperty("binary_ext").GetString();
                var expectedExt = textExt ?? binaryExt ?? "dat";
                var flags = textExt is not null ? ArchiveEntryDataFlags.Text : ArchiveEntryDataFlags.None;
                check($"detection.get_ext({name})", expectedExt, Detection.GetExt(data, flags));
            }
            check($"detection.get_file_category({name})",
                item.GetProperty("category").GetString()!,
                Detection.GetFileCategory(item.GetProperty("binary_ext").GetString()
                    ?? item.GetProperty("text_ext").GetString() ?? "dat"));
        }

        if (root.TryGetProperty("npk_decompression", out var npkDec))
        {
            check("decompression.strip_none_wrapper", npkDec.GetProperty("strip_none").GetString()!,
                Convert.ToHexString(Decompression.StripNoneWrapper(
                    Convert.FromHexString(npkDec.GetProperty("strip_none_input").GetString()!))).ToLowerInvariant());

            check("decompression.unpack_lz4_like", npkDec.GetProperty("lz4_like").GetString()!,
                Convert.ToHexString(Decompression.UnpackLz4Like(
                    Convert.FromHexString(npkDec.GetProperty("lz4_like_input").GetString()!))).ToLowerInvariant());

            check("decompression.unpack_stzb", npkDec.GetProperty("stzb").GetString()!,
                Convert.ToHexString(Decompression.UnpackStzb(
                    Convert.FromHexString(npkDec.GetProperty("stzb_input").GetString()!))).ToLowerInvariant());

            check("decompression.unpack_rotor", npkDec.GetProperty("rotor_output").GetString()!,
                Convert.ToHexString(Decompression.UnpackRotor(
                    Convert.FromHexString(npkDec.GetProperty("rotor_input").GetString()!))).ToLowerInvariant());
        }
    }

    private static void RunWpkVectors(JsonElement root, Action<string, string, string> check)
    {
        if (root.TryGetProperty("wpk_derive_key", out var deriveKeys))
        {
            foreach (var item in deriveKeys.EnumerateArray())
            {
                var length = item.GetProperty("length").GetUInt64();
                var t = (byte)item.GetProperty("t").GetUInt32();
                check($"wpk.derive_key({length},{t})", item.GetProperty("key").GetString()!,
                    Convert.ToHexString(WpkDecryption.DeriveKey(length, t)).ToLowerInvariant());
            }
        }

        if (root.TryGetProperty("wpk_stage1", out var stage1))
        {
            foreach (var item in stage1.EnumerateArray())
            {
                var payload = Convert.FromHexString(item.GetProperty("payload").GetString()!);
                var skip = item.GetProperty("skip_header").GetBoolean();
                var result = WpkDecryption.DecodePayloadStage1(payload, skip);
                check($"wpk.stage1({item.GetProperty("tag").GetString()},p={item.GetProperty("p").GetInt32()},skip={skip})",
                    item.GetProperty("output").GetString()!,
                    result is null ? "" : Convert.ToHexString(result.Value.Body).ToLowerInvariant());
                if (result is not null)
                {
                    check($"wpk.stage1.tag({skip})", item.GetProperty("decoded_tag").GetUInt32().ToString(),
                        result.Value.Tag.ToString());
                }
            }
        }

        if (root.TryGetProperty("wpk_header_decode", out var hdr))
        {
            var buffer = Convert.FromHexString(hdr.GetProperty("input").GetString()!);
            WpkDecryption.HeaderDecode(buffer);
            check("wpk.header_decode", hdr.GetProperty("output").GetString()!,
                Convert.ToHexString(buffer).ToLowerInvariant());
        }

        if (root.TryGetProperty("wpk_xor", out var xorVec))
        {
            var buffer = Convert.FromHexString(xorVec.GetProperty("input").GetString()!);
            WpkDecryption.XorLinear(buffer, 20, 0x1F);
            WpkDecryption.XorOffset(buffer, 20, 10, 0x1F);
            check("wpk.xor_linear+xor_offset", xorVec.GetProperty("output").GetString()!,
                Convert.ToHexString(buffer).ToLowerInvariant());
        }

        if (root.TryGetProperty("idx_record", out var idxRecords))
        {
            foreach (var item in idxRecords.EnumerateArray())
            {
                var (rawHash, pkgId, offset, payloadSize, hdrSize) = IdxReader.ParseIdxRecord(
                    Convert.FromHexString(item.GetProperty("record").GetString()!),
                    item.GetProperty("size").GetInt32());
                check($"wpk.idx_record.hash({item.GetProperty("size").GetInt32()})",
                    item.GetProperty("hash").GetString()!, Convert.ToHexString(rawHash).ToLowerInvariant());
                check($"wpk.idx_record.pkg({item.GetProperty("size").GetInt32()})",
                    item.GetProperty("pkg_id").GetUInt32().ToString(), pkgId.ToString());
                check($"wpk.idx_record.offset({item.GetProperty("size").GetInt32()})",
                    item.GetProperty("offset").GetUInt32().ToString(), offset.ToString());
                check($"wpk.idx_record.payload({item.GetProperty("size").GetInt32()})",
                    item.GetProperty("payload_size").GetUInt32().ToString(), payloadSize.ToString());
                check($"wpk.idx_record.hdr({item.GetProperty("size").GetInt32()})",
                    item.GetProperty("hdr_size").GetUInt32().ToString(), hdrSize.ToString());
            }
        }

        if (root.TryGetProperty("payload_window", out var windows))
        {
            foreach (var item in windows.EnumerateArray())
            {
                var data = Convert.FromHexString(item.GetProperty("data").GetString()!);
                var window = WpkPayloadWindow.Resolve(
                    (absOff, length) => absOff + length <= data.Length ? data[(int)absOff..(int)(absOff + length)] : [],
                    0, item.GetProperty("payload_size").GetUInt32(), item.GetProperty("hdr_size").GetUInt32());
                check($"wpk.payload_window.output({item.GetProperty("kind").GetString()})",
                    item.GetProperty("output").GetString()!, Convert.ToHexString(window.Payload).ToLowerInvariant());
                check($"wpk.payload_window.source({item.GetProperty("kind").GetString()})",
                    item.GetProperty("source").GetString()!, window.Source);
                check($"wpk.payload_window.hdr({item.GetProperty("kind").GetString()})",
                    item.GetProperty("out_hdr").GetUInt32().ToString(), window.HdrSize.ToString());
            }
        }

        if (root.TryGetProperty("cobl", out var cobl))
        {
            var (patched, probeLen) = new WpkPayloadProcessor().DeobfuscateCoblProbeRegion(
                Convert.FromHexString(cobl.GetProperty("input").GetString()!));
            check("wpk.cobl_probe.output", cobl.GetProperty("output").GetString()!,
                Convert.ToHexString(patched).ToLowerInvariant());
            check("wpk.cobl_probe.len", cobl.GetProperty("probe_len").GetInt32().ToString(), probeLen.ToString());
        }

        if (root.TryGetProperty("slot_score", out var scores))
        {
            var processor = new WpkPayloadProcessor();
            foreach (var item in scores.EnumerateArray())
            {
                var (score, _) = processor.ScoreSlotStage1Candidate(
                    Convert.FromHexString(item.GetProperty("data").GetString()!));
                check($"wpk.slot_score({item.GetProperty("name").GetString()})",
                    item.GetProperty("score").GetInt32().ToString(), score.ToString());
            }
        }

        if (root.TryGetProperty("xxh32", out var hashes))
        {
            foreach (var item in hashes.EnumerateArray())
            {
                var data = Convert.FromHexString(item.GetProperty("data").GetString()!);
                check($"xxh32(seed={item.GetProperty("seed").GetUInt32()})",
                    item.GetProperty("hash").GetUInt32().ToString(),
                    XxHash.Hash32(data, item.GetProperty("seed").GetUInt32()).ToString());
            }
        }
    }

    private static void RunTextureVectors(string directory, Action<string, string, string> check)
    {
        // Texture vectors live next to the algorithm vectors and are optional.
        var texturePath = Path.Combine(directory, "texture_vectors.json");
        if (File.Exists(texturePath))
        {
            using var textureDoc = JsonDocument.Parse(File.ReadAllText(texturePath));
            var textureRoot = textureDoc.RootElement;
            if (textureRoot.TryGetProperty("formats", out var formats))
            {
                foreach (var item in formats.EnumerateArray())
                {
                    var fmt = item.GetProperty("format").GetString()!;
                    var width = item.GetProperty("width").GetInt32();
                    var height = item.GetProperty("height").GetInt32();
                    var bx = item.GetProperty("block_x").GetInt32();
                    var by = item.GetProperty("block_y").GetInt32();
                    var data = Convert.FromHexString(item.GetProperty("data").GetString()!);
                    try
                    {
                        var image = TextureConverter.DecodeFormat(fmt, data, width, height, bx, by);
                        check($"texture.format({fmt},{bx}x{by})",
                            item.GetProperty("rgba").GetString()!,
                            Convert.ToHexString(image.Rgba).ToLowerInvariant());
                    }
                    catch (Exception exc)
                    {
                        check($"texture.format({fmt},{bx}x{by})", "no exception", exc.Message);
                    }
                }
            }

            if (textureRoot.TryGetProperty("containers", out var containers))
            {
                var containerIndex = -1;
                foreach (var item in containers.EnumerateArray())
                {
                    containerIndex++;
                    var ext = item.GetProperty("extension").GetString()!;
                    var data = Convert.FromHexString(item.GetProperty("data").GetString()!);
                    try
                    {
                        var image = TextureConverter.Convert(data, ext);
                        check($"texture.container[{containerIndex}]({ext}) size",
                            $"{item.GetProperty("width").GetInt32()}x{item.GetProperty("height").GetInt32()}",
                            $"{image.Width}x{image.Height}");
                        check($"texture.container[{containerIndex}]({ext}) rgba",
                            item.GetProperty("rgba").GetString()!,
                            Convert.ToHexString(image.Rgba).ToLowerInvariant());
                    }
                    catch (Exception exc)
                    {
                        check($"texture.container[{containerIndex}]({ext})", "no exception", exc.Message);
                    }
                }
            }

            // Minimal PNG writer sanity check.
            var png = new ImageData(2, 1, [255, 0, 0, 255, 0, 255, 0, 128]).ToPngBytes();
            check("texture.png.signature", "89504E470D0A1A0A", Convert.ToHexString(png, 0, 8));
            if (png.Length >= 24)
            {
                check("texture.png.width", "00000002", Convert.ToHexString(png, 16, 4));
                check("texture.png.height", "00000001", Convert.ToHexString(png, 20, 4));
            }
        }
    }

    private static void WriteTextureFailures(string directory, List<(string Name, string Expected, string Actual)> textureFailures)
    {
        var failuresPath = Path.Combine(directory, "texture_failures.json");
        if (textureFailures.Count > 0)
        {
            using var writer = File.CreateText(failuresPath);
            writer.WriteLine("[");
            for (var i = 0; i < textureFailures.Count; i++)
            {
                var (name, expected, actual) = textureFailures[i];
                writer.WriteLine($"  {{\"name\": \"{name}\", \"expected\": \"{expected}\", \"actual\": \"{actual}\"}}{(i + 1 < textureFailures.Count ? "," : "")}");
            }
            writer.WriteLine("]");
        }
        else if (File.Exists(failuresPath))
        {
            File.Delete(failuresPath);
        }
    }

    private static void RunAudioVectors(string directory, Action<string, string, string> check)
    {
        // Audio/video vectors live next to the algorithm vectors and are optional.
        var audioPath = Path.Combine(directory, "audio_vectors.json");
        if (File.Exists(audioPath))
        {
            using var audioDoc = JsonDocument.Parse(File.ReadAllText(audioPath));
            var audioRoot = audioDoc.RootElement;

            if (audioRoot.TryGetProperty("wem_pcm", out var pcmCases))
            {
                foreach (var item in pcmCases.EnumerateArray())
                {
                    var name = item.GetProperty("name").GetString()!;
                    var input = Convert.FromHexString(item.GetProperty("input").GetString()!);
                    check($"wem.wav({name})", item.GetProperty("output").GetString()!,
                        Convert.ToHexString(Wem.ToWav(input)).ToLowerInvariant());
                    var expectedProbe = item.GetProperty("probe");
                    var info = Wem.Probe(input);
                    check($"wem.probe.codec({name})", expectedProbe.GetProperty("codec").GetString()!, info.Codec);
                    check($"wem.probe.channels({name})", expectedProbe.GetProperty("channels").GetInt32().ToString(),
                        info.Channels.ToString());
                    check($"wem.probe.samples({name})", expectedProbe.GetProperty("duration_samples").GetInt64().ToString(),
                        info.DurationSamples.ToString());
                }
            }

            if (audioRoot.TryGetProperty("wem_vorbis_triad", out var triad))
            {
                var input = Convert.FromHexString(triad.GetProperty("input").GetString()!);
                check("wem.ogg(triad)", triad.GetProperty("output").GetString()!,
                    Convert.ToHexString(Wem.ToOgg(input)).ToLowerInvariant());
                var expectedProbe = triad.GetProperty("probe");
                var info = Wem.Probe(input);
                check("wem.probe.codec(triad)", expectedProbe.GetProperty("codec").GetString()!, info.Codec);
                check("wem.probe.samples(triad)", expectedProbe.GetProperty("duration_samples").GetInt64().ToString(),
                    info.DurationSamples.ToString());
            }

            if (audioRoot.TryGetProperty("wem_opus", out var opusVec))
            {
                var input = Convert.FromHexString(opusVec.GetProperty("input").GetString()!);
                check("wem.opus", opusVec.GetProperty("output").GetString()!,
                    Convert.ToHexString(Wem.ToOpus(input)).ToLowerInvariant());
                var expectedProbe = opusVec.GetProperty("probe");
                var info = Wem.Probe(input);
                check("wem.probe.codec(opus)", expectedProbe.GetProperty("codec").GetString()!, info.Codec);
                check("wem.probe.samples(opus)", expectedProbe.GetProperty("duration_samples").GetInt64().ToString(),
                    info.DurationSamples.ToString());
            }

            if (audioRoot.TryGetProperty("bnk", out var bnkVec))
            {
                var input = Convert.FromHexString(bnkVec.GetProperty("input").GetString()!);
                var media = BnkContainer.ExtractWemMedia(input);
                var expectedFiles = bnkVec.GetProperty("files");
                check("bnk.fileCount", expectedFiles.GetArrayLength().ToString(), media.Count.ToString());
                var index = 0;
                foreach (var item in expectedFiles.EnumerateArray())
                {
                    var fields = item.EnumerateArray().ToArray();
                    check($"bnk.file[{index}].id", fields[0].GetString()!, media[index].ShortId.ToString());
                    check($"bnk.file[{index}].data", fields[1].GetString()!,
                        Convert.ToHexString(media[index].Wem).ToLowerInvariant());
                    index++;
                }
            }

            if (audioRoot.TryGetProperty("nbs", out var nbsVec))
            {
                var input = Convert.FromHexString(nbsVec.GetProperty("input").GetString()!);
                var video = Nbs.Parse(input);
                var expectedInfo = nbsVec.GetProperty("info");
                check("nbs.width", expectedInfo.GetProperty("width").GetInt32().ToString(), video.Width.ToString());
                check("nbs.height", expectedInfo.GetProperty("height").GetInt32().ToString(), video.Height.ToString());
                check("nbs.fps", expectedInfo.GetProperty("fps").GetInt32().ToString(), video.Fps.ToString());
                check("nbs.frames", expectedInfo.GetProperty("frame_count").GetInt32().ToString(),
                    video.FrameCount.ToString());
                check("nbs.ivf", nbsVec.GetProperty("ivf").GetString()!,
                    Convert.ToHexString(Nbs.ToIvf(video)).ToLowerInvariant());
                check("nbs.mkv", nbsVec.GetProperty("mkv").GetString()!,
                    Convert.ToHexString(Nbs.ToMkv(video)).ToLowerInvariant());
                if (video.Audio is { } audio)
                {
                    check("nbs.audio.seconds", expectedInfo.GetProperty("audio_seconds").GetDouble().ToString("F6"),
                        audio.Seconds.ToString("F6"));
                }
            }
        }
    }

    private static void RunExtraVectors(string testsDirectory, Action<string, string, string> check)
    {
        BindictCommand.RunVectors(testsDirectory, check);
        MeshCommand.RunVectors(testsDirectory, check);
        RunCustomXmlVectors(testsDirectory, check);
        RunPluginVectors(testsDirectory, check);
    }

    /// <summary>
    /// Runs the vector files contributed by game plugins; each case is delegated
    /// to the plugin so the CLI keeps no game-specific test code.
    /// </summary>
    private static void RunPluginVectors(string testsDirectory, Action<string, string, string> check)
    {
        foreach (var plugin in GamePlugins.Installed)
        {
            if (plugin.SelfTest is not { } selfTest)
            {
                continue;
            }

            var path = Path.Combine(testsDirectory, selfTest.VectorsFileName);
            if (!File.Exists(path))
            {
                continue;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                var kind = entry.GetProperty("kind").GetString() ?? "unknown";
                var name = entry.TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString() ?? "unnamed"
                    : "unnamed";
                var expected = entry.TryGetProperty("expected", out var expectedElement)
                    ? expectedElement.GetString() ?? string.Empty
                    : string.Empty;

                string actual;
                try
                {
                    if (!selfTest.TryRun(kind, entry, out actual))
                    {
                        actual = $"UNKNOWN-KIND: {kind}";
                    }
                }
                catch (Exception exception)
                {
                    actual = $"EXCEPTION: {exception.Message}";
                }

                check($"{plugin.GameId}.{kind}({name})", expected, actual);
            }
        }
    }

    private static void RunCustomXmlVectors(string testsDirectory, Action<string, string, string> check)
    {
        var path = Path.Combine(testsDirectory, "xml_vectors.json");
        if (!File.Exists(path))
        {
            return;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            var name = entry.GetProperty("name").GetString() ?? "unnamed";
            var input = Convert.FromHexString(entry.GetProperty("input").GetString() ?? string.Empty);
            var expected = entry.GetProperty("expected").GetString() ?? string.Empty;
            string actual;
            try
            {
                actual = CustomBinXmlExporter.Convert(input);
            }
            catch (Exception exception)
            {
                actual = $"EXCEPTION: {exception.Message}";
            }
            check($"xmlconverter.convert({name})", expected, actual);
        }
    }

    private static string? FindVectorsFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "vectors.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return null;
    }
}
