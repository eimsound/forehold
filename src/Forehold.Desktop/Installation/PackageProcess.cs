using System.Diagnostics;

namespace Forehold.Desktop.Installation;

internal static class PackageProcess
{
    internal static ProcessStartInfo StartInfo(InstallCommand command, TerminalDisplay? terminal)
    {
        var info = new ProcessStartInfo(command.File)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = "/"
        };
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        info.Environment["LANG"] = "C.UTF-8";
        if (terminal != null)
        {
            info.Environment["HOME"] = terminal.Home;
            if (terminal.RuntimeDirectory != null) info.Environment["XDG_RUNTIME_DIR"] = terminal.RuntimeDirectory;
            if (terminal.Wayland != null)
            {
                info.Environment["WAYLAND_DISPLAY"] = terminal.Wayland;
                info.Environment["QT_QPA_PLATFORM"] = "wayland";
            }
            else
            {
                info.Environment["DISPLAY"] = terminal.X11;
                if (terminal.Authority != null) info.Environment["XAUTHORITY"] = terminal.Authority;
            }
        }
        return info;
    }

    // Authorization stays in the system agent or terminal PTY. Never prompt on stdin or forward raw package logs.
    internal static async Task<int> RunAsync(ProcessStartInfo info)
    {
        using var process = Process.Start(info) ?? throw new InvalidOperationException();
        process.StandardInput.Close();
        using var stop = new CancellationTokenSource();
        Task output = DrainAsync(process.StandardOutput.BaseStream, stop.Token);
        Task error = DrainAsync(process.StandardError.BaseStream, stop.Token);
        await process.WaitForExitAsync().ConfigureAwait(false);
        // A service may have inherited the write end. Do not wait indefinitely for EOF.
        stop.Cancel();
        var drained = Task.WhenAll(output, error);
        if (!drained.IsCompleted)
            await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        return process.ExitCode;
    }

    internal static async Task DrainAsync(Stream stream, CancellationToken token)
    {
        byte[] buffer = new byte[8192];
        try
        {
            while (!token.IsCancellationRequested && await stream.ReadAsync(buffer, token).ConfigureAwait(false) != 0) { }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (IOException) { }
    }
}
