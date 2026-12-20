using System.Diagnostics;
using System.Text.Json;

namespace NeoXtractor.Gui.Workers;

internal sealed class WorkerConnection : IDisposable
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Process _process;
    private readonly SemaphoreSlim _calls = new(1, 1);
    private readonly Lock _writes = new();
    private bool _disposed;

    public int ProcessId => _process.Id;

    private WorkerConnection(Process process)
    {
        _process = process;
        _input = process.StandardOutput.BaseStream;
        _output = process.StandardInput.BaseStream;
    }

    public static Task<WorkerConnection> StartAsync(CancellationToken token, string mode = "--archive-worker") =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the application.");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            };
            if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(WorkerConnection).Assembly.Location);
            start.ArgumentList.Add(mode);
            var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the worker.");
            try
            {
                token.ThrowIfCancellationRequested();
                return new WorkerConnection(process);
            }
            catch
            {
                process.StandardInput.Close();
                Stop(process);
                throw;
            }
        }, token);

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
                var reply = WorkerWire.Read<WorkerReply>(_input);
                var data = WorkerWire.ReadBytes(_input);
                var source = WorkerWire.ReadBytes(_input);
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
            WorkerWire.Write(_output, request);
            _output.Flush();
        }
    }

    public void Dispose()
    {
        _calls.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _output.Dispose();
            _input.Dispose();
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
