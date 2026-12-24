using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Serilog;

namespace TutorArchier.UI.Services;

/// <summary>
/// One running app per user session. A second one would pick up the job the first is working on, and both would write
/// to the same files. Starting the exe again (dropping a folder on it, say) hands the folder to the open window instead.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string Name = "TutorArchier.SingleInstance";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(Mutex mutex, bool isFirst)
    {
        _mutex = mutex;
        IsFirst = isFirst;
    }

    public bool IsFirst { get; }

    /// <summary>Keep the result until the process ends: the name is taken for as long as someone has the mutex open.</summary>
    public static SingleInstance Claim()
    {
        // Held by existing, not by locking, so it's released even by a crash.
        var mutex = new Mutex(initiallyOwned: false, $@"Local\{Name}", out var created);
        return new SingleInstance(mutex, created);
    }

    /// <summary>Pipes are machine-wide, unlike the "Local\" mutex, so the name carries the session.</summary>
    private static string PipeName { get; } = $"{Name}.{Process.GetCurrentProcess().SessionId}";

    /// <summary>Second instance: passes the folder ("" for none) to the first.</summary>
    /// <returns>False when the first one doesn't answer, e.g. because it's just closing.</returns>
    public static bool TryHandOver(string? folder)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(ConnectTimeout);
            // Only the process the user just started may bring a window to the front; pass that right on.
            _ = AllowSetForegroundWindow(-1);
            pipe.Write(Encoding.UTF8.GetBytes(folder ?? ""));
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>First instance: calls <paramref name="onStarted"/> (on a worker thread) for every later start.</summary>
    public void Listen(Action<string> onStarted) => _ = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                onStarted(await reader.ReadToEndAsync(_stop.Token));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Single-instance pipe failed; listening again");
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
    });

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _mutex.Dispose();
    }

#pragma warning disable SYSLIB1054 // DllImport keeps this file free of unsafe code / source-generated marshalling.
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
#pragma warning restore SYSLIB1054
}
