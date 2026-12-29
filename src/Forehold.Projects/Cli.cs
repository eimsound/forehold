using System.Diagnostics;
using System.Text;

namespace Forehold.Projects;

public delegate Task<(int ExitCode, string Output)> Cli(string executable, string directory,
    IReadOnlyList<string> arguments, CancellationToken cancellation);

internal static class Local
{
    internal static Task<(int ExitCode, string Output)> Run(string executable, string directory,
        IReadOnlyList<string> arguments, CancellationToken cancellation) =>
        RunWithInput(executable, directory, arguments, null, cancellation);

    internal static async Task<(int ExitCode, string Output)> RunWithInput(string executable, string directory,
        IReadOnlyList<string> arguments, byte[]? input, CancellationToken cancellation)
    {
        var result = await Execute(executable, directory, arguments, input, cancellation);
        return (result.ExitCode, result.Output);
    }

    internal static ProcessStartInfo StartInfo(string executable, string directory, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        // Inherit interpolation variables, credentials, helpers and proxy configuration.
        // The selected engine and project inputs take precedence over ambient defaults.
        if (arguments is ["--host" or "--url" or "--address", var endpoint, ..])
        {
            var env = info.Environment;
            foreach (var key in new[] { "DOCKER_CONTEXT", "CONTAINER_CONNECTION", "COMPOSE_FILE",
                "COMPOSE_ENV_FILES", "COMPOSE_DISABLE_ENV_FILE", "COMPOSE_PROFILES", "COMPOSE_PROJECT_NAME" })
                env.Remove(key);
            env["DOCKER_HOST"] = env["CONTAINER_HOST"] = endpoint;
            if (arguments is ["--address", _, "--namespace", var ns, ..])
            {
                env["CONTAINERD_ADDRESS"] = endpoint;
                env["CONTAINERD_NAMESPACE"] = ns;
            }
        }
        return info;
    }

    static async Task<string> Drain(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        int length;
        while ((length = await stream.ReadAsync(block, ct)) > 0)
        {
            if (buffer.Length + length > 4194304) throw new InvalidDataException("CLI output exceeds 4 MiB.");
            buffer.Write(block, 0, length);
        }
        return new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    internal static async Task<(int ExitCode, string Output, string Error)> Execute(string executable, string directory,
        IReadOnlyList<string> arguments, byte[]? input, CancellationToken ct, Action? beforeStart = null)
    {
        var info = StartInfo(executable, directory, arguments);
        ct.ThrowIfCancellationRequested();
        beforeStart?.Invoke();
        using var process = Process.Start(info) ?? throw new IOException();
        try
        {
            var output = Drain(process.StandardOutput.BaseStream, ct);
            var error = Drain(process.StandardError.BaseStream, ct);
            if (input != null)
            {
                try { await process.StandardInput.BaseStream.WriteAsync(input, ct); }
                catch (IOException) { /* Provider closed stdin early. Collect its actual exit status. */ }
            }
            process.StandardInput.BaseStream.Close();
            await await Task.WhenAny(output, error);
            await Task.WhenAll(output, error);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
