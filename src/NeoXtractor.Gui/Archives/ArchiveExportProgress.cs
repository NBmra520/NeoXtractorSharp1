using Avalonia.Controls;
using Avalonia.Threading;
using NeoXtractor.Core.Archives;

namespace NeoXtractor.Gui.Archives;

/// <summary>Displays export progress and ignores callbacks from completed exports.</summary>
internal sealed class ArchiveExportProgress(Control panel, ProgressBar bar, TextBlock text)
{
    private int _generation;

    public bool IsActive { get; private set; }

    public IProgress<ArchiveExportUpdate> Begin(string title, int total)
    {
        IsActive = true;
        text.Text = $"{title} 0/{total}";
        bar.Maximum = Math.Max(1, total);
        bar.Value = 0;
        panel.IsVisible = true;

        var generation = ++_generation;
        return new Reporter(total, (value, count) =>
        {
            if (IsActive && generation == _generation)
            {
                bar.Value = value;
                text.Text = $"{title} {value}/{count}";
            }
        });
    }

    public void ShowCancelling()
    {
        _generation++;
        text.Text = "Cancelling…";
    }

    public void End()
    {
        IsActive = false;
        panel.IsVisible = false;
        bar.Value = 0;
        text.Text = string.Empty;
    }

    private sealed class Reporter(int total, Action<int, int> apply) : IProgress<ArchiveExportUpdate>
    {
        private readonly int _total = Math.Max(1, total);
        private long _lastTick;

        public void Report(ArchiveExportUpdate update)
        {
            var value = update.Completed;
            var now = Environment.TickCount64;
            if (value < _total && now - _lastTick < 50)
            {
                return;
            }

            _lastTick = now;
            Dispatcher.UIThread.Post(() => apply(value, _total), DispatcherPriority.Normal);
        }
    }
}
