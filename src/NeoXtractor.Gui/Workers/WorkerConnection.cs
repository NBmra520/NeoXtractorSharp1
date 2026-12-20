using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;

namespace NeoXtractor.Gui.Workers;

internal sealed class WorkerConnection : IDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly Process _process;
    private readonly SemaphoreSlim _calls = new(1, 1);
    private readonly Lock _writes = new();
    private bool _disposed;

    public int ProcessId => _process.Id;

    private WorkerConnection(NamedPipeServerStream pipe, Process process)
    {
        _pipe = pipe;
        _process = process;
    }

    public static async Task<WorkerConnection> StartAsync(CancellationToken token, string mode = "--archive-worker")
    {
        var name = $"neoxtractor-{Guid.NewGuid():N}";
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Process? process = null;
        try
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the application.");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
            }
            start.ArgumentList.Add(mode);
            start.ArgumentList.Add(name);
            process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the archive worker.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            return new WorkerConnection(pipe, process);
        }
        catch
        {
            pipe.Dispose();
            Stop(process);
            throw;
        }
    }

    public T Call<T>(string operation, object? arguments = null, CancellationToken token = default,
        Action<JsonElement>? progress = null) =>
        Exchange<T>(operation, arguments, token, progress).Value;

    public (T Value, byte[]? Data, byte[]? Source) Exchange<T>(string operation, object? arguments = null,
        CancellationToken token = default, Action<JsonElement>? progress = null)
    {
        _calls.Wait(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            var id = Guid.NewGuid();
            Send(new WorkerRequest(id, operation, WorkerWire.Value(arguments)));
            using var registration = token.Register(() =>
            {
                try { Send(new WorkerRequest(id, "cancel", WorkerWire.Value<object?>(null))); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            });
            while (true)
            {
                var reply = WorkerWire.Read<WorkerReply>(_pipe);
                var data = WorkerWire.ReadBytes(_pipe);
                var source = WorkerWire.ReadBytes(_pipe);
                if (reply.Id != id) throw new InvalidDataException("Mismatched worker response.");
                if (reply.Progress)
                {
                    progress?.Invoke(reply.Value);
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (reply.Error is not null) throw new InvalidOperationException(reply.Error);
                return (WorkerWire.Get<T>(reply.Value), data, source);
            }
        }
        finally { _calls.Release(); }
    }

    private void Send(WorkerRequest request)
    {
        lock (_writes)
        {
            WorkerWire.Write(_pipe, request);
            _pipe.Flush();
        }
    }

    public void Dispose()
    {
        _calls.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _pipe.Dispose();
            Stop(_process);
        }
        finally { _calls.Release(); }
    }

    private static void Stop(Process? process)
    {
        if (process is null) return;
        using (process)
        {
            try
            {
                if (!process.WaitForExit(2000))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2000);
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }
}
