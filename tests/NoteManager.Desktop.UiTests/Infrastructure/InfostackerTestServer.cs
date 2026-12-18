using System.Collections.Concurrent;
using System.Diagnostics;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests.Infrastructure;

internal sealed class InfostackerTestServer(Process process, Uri address) : IDisposable
{
    public Uri Address { get; } = address;

    public static async Task<InfostackerTestServer> StartAsync(string workspace)
    {
        var configured = Environment.GetEnvironmentVariable("NOTEMANAGER_INFOSTACKER_SERVICE");
        var directory = Path.GetFullPath(configured ?? Path.Combine(
            UiTestPaths.RepositoryRoot, "..", "InfostackerService"));
        var project = Path.Combine(directory, "Infostacker.csproj");
        if (!File.Exists(project))
        {
            var reason = $"Missing {project}. Set NOTEMANAGER_INFOSTACKER_SERVICE to the service checkout.";
            if (configured is null)
            {
                Assert.Ignore(reason);
            }
            throw new FileNotFoundException(reason);
        }

        // Build the checkout on every run. Kestrel chooses a free loopback port atomically.
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["MSBUILDDISABLENODEREUSE"] = "1", ["UseSharedCompilation"] = "false" },
            ArgumentList =
            {
                "run", "--project", project, "--no-launch-profile", "--configuration", "Release",
                "--artifacts-path", Path.Combine(workspace, "build"),
                "--", "--urls=http://127.0.0.1:0", "--SeqServer=",
                "--NotesFolder=" + Path.Combine(workspace, "notes"),
                "--Logging:FilePath=" + Path.Combine(workspace, "server.log"),
                "--Logging:LogLevel:Default=Information"
            }
        };
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new ConcurrentQueue<string>();
        var server = new Process { StartInfo = start, EnableRaisingEvents = true };
        server.OutputDataReceived += Capture;
        server.ErrorDataReceived += Capture;
        server.Exited += (_, _) => ready.TrySetException(
            new InvalidOperationException($"Infostacker exited with code {server.ExitCode}."));
        server.Start();
        try
        {
            server.BeginOutputReadLine();
            server.BeginErrorReadLine();
            return new(server, await ready.Task.WaitAsync(TimeSpan.FromMinutes(2)));
        }
        catch (Exception exception)
        {
            Stop(server);
            throw new InvalidOperationException("Infostacker failed to start.\n" +
                string.Join(Environment.NewLine, output), exception);
        }

        void Capture(object sender, DataReceivedEventArgs args)
        {
            if (args.Data is not { } line)
            {
                return;
            }

            output.Enqueue(line);
            const string marker = "Now listening on: ";
            var index = line.IndexOf(marker, StringComparison.Ordinal);
            if (index >= 0 && Uri.TryCreate(line[(index + marker.Length)..], UriKind.Absolute, out var uri)
                && uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.Port > 0)
            {
                ready.TrySetResult(uri);
            }
        }
    }

    public void Dispose() => Stop(process);

    private static void Stop(Process server)
    {
        using (server)
        {
            if (!server.HasExited)
            {
                server.Kill(entireProcessTree: true);
            }
            server.WaitForExit();
        }
    }
}
