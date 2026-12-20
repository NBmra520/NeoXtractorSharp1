using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using NeoXtractor.Gui.Archives;

namespace NeoXtractor.Gui.Views;

internal sealed class TaskManagerWindow : Window
{
    private readonly ArchiveExportController _controller;
    private readonly ListBox _list = new();
    private readonly TextBlock _details = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly ProgressBar _progress = new();
    private readonly Button _cancel = new() { Content = "Cancel Task" };

    public TaskManagerWindow(ArchiveExportController controller)
    {
        _controller = controller;
        Title = "Task Manager";
        Width = 680;
        Height = 420;
        MinWidth = 400;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new Grid { Margin = new Thickness(12), RowDefinitions = new RowDefinitions("*,Auto,Auto,Auto"), RowSpacing = 8 };
        panel.Children.Add(_list);
        Grid.SetRow(_progress, 1);
        panel.Children.Add(_progress);
        var scroll = new ScrollViewer { Content = _details, MaxHeight = 140 };
        Grid.SetRow(scroll, 2);
        panel.Children.Add(scroll);
        _cancel.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetRow(_cancel, 3);
        panel.Children.Add(_cancel);
        Content = panel;
        _list.SelectionChanged += (_, _) => ShowDetails();
        _cancel.Click += async (_, _) =>
        {
            if (_list.SelectedIndex >= 0 && _list.SelectedIndex < _controller.Tasks.Count)
                await _controller.CancelAsync(_controller.Tasks[_list.SelectedIndex]);
        };
        controller.Changed += Refresh;
        Closed += (_, _) => controller.Changed -= Refresh;
        Refresh();
    }

    private void Refresh()
    {
        Title = _controller.QueueWorkerProcessId is { } pid ? $"Task Manager · Queue PID {pid}" : "Task Manager";
        var selected = _list.SelectedIndex;
        _list.ItemsSource = _controller.Tasks.Select(task => task.Summary).ToArray();
        _list.SelectedIndex = selected >= 0 ? selected : _controller.Tasks.Count > 0 ? 0 : -1;
        ShowDetails();
    }

    private void ShowDetails()
    {
        var index = _list.SelectedIndex;
        if (index < 0 || index >= _controller.Tasks.Count)
        {
            _details.Text = "No export tasks.";
            _cancel.IsEnabled = false;
            _progress.Value = 0;
            return;
        }
        var task = _controller.Tasks[index];
        _progress.Maximum = Math.Max(1, task.Total);
        _progress.Value = task.Completed;
        _details.Text = $"{task.Archive}\n{task.Destination}\n{task.Status}" +
            (task.WorkerProcessId is { } pid ? $" · Worker PID {pid}" : "") +
            (task.Failures.Count == 0 ? "" : "\n" + string.Join("\n", task.Failures.Take(50)) + (task.Failures.Count > 50 ? $"\n… {task.Failures.Count - 50} more failures" : ""));
        _cancel.IsEnabled = task.IsActive && task.Status != "Cancelling";
    }
}
