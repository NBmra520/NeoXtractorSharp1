using System.Text;
using NeoXtractor.Core.Archives;
using NeoXtractor.Core.Audio;
using NeoXtractor.Core.Audio.Wwise.Mapping;
using NeoXtractor.Core.Formats;
using NeoXtractor.Core.Mesh;
using NeoXtractor.Core.Plugins;
using NeoXtractor.Plugin.InflaNew.Mesh;

namespace NeoXtractor.Plugin.InflaNew;

public abstract class InflaPlugin : GamePlugin, IWwiseMediaNames
{
    protected InflaPlugin()
    {
        RegisterCapability<IWwiseMediaNames>(this);
        RegisterCapability<ILooseFileDecoder>(new InflaResDecoder());
        RegisterCapability<IMeshParser>(new InflaMeshParser());
    }

    private static readonly Lazy<Dictionary<uint, Dictionary<string, AudioBankTrack>>> Names = new(LoadNames);

    public AudioBankTrack? ResolveMedia(uint id, string path)
    {
        if (!Names.Value.TryGetValue(id, out var variants))
        {
            return null;
        }

        var segments = path.Split(['/', '\\']);
        for (var i = segments.Length - 2; i >= 0; i--)
        {
            var language = segments[i].ToLowerInvariant() switch
            {
                "china" or "chinese(prc)" => "Chinese(PRC)",
                "english" or "english(us)" => "English(US)",
                "sfx" => "SFX",
                _ => null
            };
            if (language is not null)
            {
                return variants.GetValueOrDefault(language) ?? variants.GetValueOrDefault("SFX");
            }
        }

        return variants.Values.Distinct().Count() == 1 ? variants.Values.First() : null;
    }

    private static Dictionary<uint, Dictionary<string, AudioBankTrack>> LoadNames()
    {
        var events = WwiseIndexFile.ParseBinary(ReadResource("wwise_events.bin"));
        var rows = Encoding.UTF8.GetString(NxzContainer.Decompress(ReadResource("wem_names.bin")));
        var names = new Dictionary<uint, Dictionary<string, AudioBankTrack>>();
        // Each row stores media ID, language, source stem and comma-separated event IDs.
        foreach (var row in rows.Split('\n'))
        {
            var fields = row.Split('\t');
            var id = uint.Parse(fields[0], System.Globalization.CultureInfo.InvariantCulture);
            var stem = ArchiveExportPath.FromEntryName(fields[2] + "_" + fields[0]);
            var labels = fields[3].Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => events[uint.Parse(value, System.Globalization.CultureInfo.InvariantCulture)]);
            var label = string.Join(", ", labels);
            var track = new AudioBankTrack(label.Length == 0 ? stem : $"{stem} | {label}", stem);
            if (!names.TryGetValue(id, out var variants))
            {
                names.Add(id, variants = []);
            }
            variants.Add(fields[1], track);
        }
        return names;
    }

    private static byte[] ReadResource(string name)
    {
        using var stream = typeof(InflaPlugin).Assembly.GetManifestResourceStream($"InflaNew.{name}")
            ?? throw new InvalidDataException($"Missing Wwise index: {name}");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
