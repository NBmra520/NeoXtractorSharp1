namespace NeoXtractor.Gui.Viewers;

/// <summary>Viewer ordering and best-viewer selection (gui/utils/viewer.py).</summary>
public static class ViewerRegistry
{
    public static IReadOnlyList<Func<ViewerBase>> Factories { get; } = new Func<ViewerBase>[]
    {
        () => new HexViewer(),
        () => new CodeEditorViewer(),
        () => new TextureViewer(),
        () => new MeshViewer(),
        () => new GimViewer(),
        () => new SceneViewer(),
        () => new AnimationViewer(),
        () => new AudioBankViewer(),
        () => new AudioViewer(),
        () => new VideoViewer(),
        () => new CocosViewer(),
        () => new PycViewer(),
    };

    public static List<ViewerBase> CreateAll() => Factories.Select(factory => factory()).ToList();

    public static int FindBestViewerIndex(IReadOnlyList<ViewerBase> viewers, string extension, bool isText,
        string? sourceExtension = null)
    {
        var normalized = extension.TrimStart('.').ToLowerInvariant();
        if (normalized == "scn" || string.Equals(sourceExtension?.TrimStart('.'), "scn", StringComparison.OrdinalIgnoreCase))
        {
            for (var index = 0; index < viewers.Count; index++)
                if (viewers[index] is SceneViewer { Available: true }) return index;
        }
        if (normalized is "animation" or "cpdanimation" ||
            sourceExtension?.TrimStart('.').ToLowerInvariant() is "animation" or "cpdanimation")
        {
            for (var index = 0; index < viewers.Count; index++)
                if (viewers[index] is AnimationViewer) return index;
        }
        if (normalized == "gim" || string.Equals(sourceExtension?.TrimStart('.'), "gim", StringComparison.OrdinalIgnoreCase))
        {
            for (var index = 0; index < viewers.Count; index++)
                if (viewers[index] is GimViewer { Available: true }) return index;
        }
        for (var i = 0; i < viewers.Count; i++)
        {
            if (viewers[i] is GimViewer or SceneViewer) continue;
            if (viewers[i].Accepts(normalized))
            {
                return i;
            }
        }

        for (var i = 0; i < viewers.Count; i++)
        {
            if (isText && viewers[i] is CodeEditorViewer)
            {
                return i;
            }
        }

        for (var i = 0; i < viewers.Count; i++)
        {
            if (viewers[i] is HexViewer)
            {
                return i;
            }
        }

        return -1;
    }
}
