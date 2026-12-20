using System.IO.Pipes;
using NeoXtractor.Core.Archives;

namespace NeoXtractor.Gui.Workers;

internal sealed class ExportQueueHost : IDisposable
{
    private sealed class Job(QueueJobRequest request)
    {
        public ExportRecipe? Recipe { get; set; } = request.Recipe;
        public ExportTaskItem Snapshot { get; set; } = new(request.Id, request.Archive,
            request.Recipe.Request.Destination, request.Title, request.Recipe.Request.Items.Length);
        public CancellationTokenSource Cancellation { get; } = new();
    }

    private readonly Lock _gate = new();
    private readonly List<Job> _jobs = [];
    private readonly Queue<Job> _pending = new();
    private Task _pump = Task.CompletedTask;
    private bool _running;
    private bool _stopping;

    public static void Run(string name)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(30000);
        using var host = new ExportQueueHost();
        try
        {
            while (true)
            {
                var request = WorkerWire.Read<WorkerRequest>(pipe);
                if (request.Operation == "cancel") continue;
                WorkerReply reply;
                try
                {
                    object result = request.Operation switch
                    {
                        "enqueue" => host.Enqueue(WorkerWire.Get<QueueJobRequest>(request.Arguments)),
                        "tasks" => host.Snapshot(),
                        "cancel-task" => host.Cancel(WorkerWire.Get<Guid>(request.Arguments)),
                        "stop" => host.Stop(),
                        _ => throw new InvalidOperationException("Unknown export queue operation.")
                    };
                    reply = new WorkerReply(request.Id, WorkerWire.Value(result));
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    reply = new WorkerReply(request.Id, WorkerWire.Value<object?>(null), exception.Message);
                }
                WorkerWire.Write(pipe, reply);
                WorkerWire.WriteBytes(pipe, null);
                WorkerWire.WriteBytes(pipe, null);
                pipe.Flush();
                if (request.Operation == "stop") break;
            }
        }
        catch (IOException) { }
    }

    private ExportTaskItem[] Enqueue(QueueJobRequest request)
    {
        lock (_gate)
        {
            if (_stopping) throw new InvalidOperationException("The export queue is closing.");
            if (_jobs.Any(job => job.Snapshot.Id == request.Id)) return Snapshot();
            var job = new Job(request);
            _jobs.Add(job);
            _pending.Enqueue(job);
            if (!_running)
            {
                _running = true;
                _pump = Task.Run(PumpAsync);
            }
            return Snapshot();
        }
    }

    private ExportTaskItem[] Snapshot()
    {
        lock (_gate) return _jobs.Select(job => job.Snapshot).ToArray();
    }

    private ExportTaskItem[] Cancel(Guid id)
    {
        lock (_gate)
        {
            var job = _jobs.Find(candidate => candidate.Snapshot.Id == id);
            if (job?.Snapshot.IsActive == true)
            {
                job.Snapshot = job.Snapshot with
                {
                    Status = job.Snapshot.Status == "Queued" ? "Cancelled" : "Cancelling"
                };
                job.Cancellation.Cancel();
            }
            return Snapshot();
        }
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            Job job;
            lock (_gate)
            {
                if (!_pending.TryDequeue(out var next))
                {
                    _running = false;
                    return;
                }
                job = next;
                if (!job.Snapshot.IsActive)
                {
                    job.Recipe = null;
                    job.Cancellation.Dispose();
                    continue;
                }
                job.Snapshot = job.Snapshot with { Status = "Running" };
            }

            try
            {
                var progress = new Reporter<ArchiveExportUpdate>(update =>
                {
                    lock (_gate) job.Snapshot = job.Snapshot with { Completed = update.Completed };
                });
                var process = new Reporter<int>(pid =>
                {
                    lock (_gate) job.Snapshot = job.Snapshot with { WorkerProcessId = pid };
                });
                var result = await RemoteArchiveReader.ExportAsync(job.Recipe!, job.Cancellation.Token, progress, process)
                    .ConfigureAwait(false);
                lock (_gate)
                {
                    job.Snapshot = job.Snapshot with
                    {
                        Completed = job.Snapshot.Total,
                        Errors = result.Failures.Select(failure => $"{failure.Filename}: {failure.Message}").ToArray(),
                        Status = result.Failed > 0 ? "Completed with errors" : "Completed"
                    };
                }
            }
            catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
            {
                lock (_gate) job.Snapshot = job.Snapshot with { Status = "Cancelled" };
            }
            catch (Exception exception)
            {
                lock (_gate) job.Snapshot = job.Snapshot with { Status = "Failed", Errors = [exception.Message] };
            }
            finally
            {
                lock (_gate)
                {
                    job.Recipe = null;
                    job.Cancellation.Dispose();
                }
            }
        }
    }

    private bool Stop()
    {
        Task pump;
        lock (_gate)
        {
            _stopping = true;
            foreach (var job in _jobs.Where(job => job.Snapshot.IsActive)) Cancel(job.Snapshot.Id);
            pump = _pump;
        }
        pump.GetAwaiter().GetResult();
        return true;
    }

    public void Dispose() => Stop();

    private sealed class Reporter<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
