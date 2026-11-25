using System.Net;
using System.Net.Sockets;
using TqSdk.Supervisor;

namespace TqSdk.Supervisor.Tests;

public sealed class ChildProcessSupervisorTests
{
    [Fact]
    public async Task StartsCapturesOutputAndStops()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TempDirectory();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new ChildProcessSupervisor(new SupervisorOptions
        {
            Name = "supervisor-test",
            ExecutablePath = "/bin/sh",
            Arguments = ["-c", "trap 'exit 0' TERM; echo ready; sleep 30"],
            LogDirectory = temp.Path,
            RestartDelay = TimeSpan.FromMilliseconds(50),
            MaxRestarts = 0,
        });
        supervisor.OutputLine += line =>
        {
            if (line == "ready") ready.TrySetResult();
        };

        await supervisor.StartAsync();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SupervisorStatus.Running, supervisor.Status);

        await supervisor.StopAsync();
        Assert.Equal(SupervisorStatus.Stopped, supervisor.Status);
        var log = await File.ReadAllTextAsync(Path.Combine(temp.Path, "supervisor-test.log"));
        Assert.Contains("ready", log);
    }

    [Fact]
    public async Task WaitsForHealthEndpointBeforeRunning()
    {
        if (!OperatingSystem.IsLinux()) return;
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var serving = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            try
            {
                while (!serving.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync();
                    context.Response.StatusCode = 200;
                    context.Response.Close();
                }
            }
            catch (Exception) when (serving.IsCancellationRequested)
            {
                // Test shutdown.
            }
            catch (HttpListenerException) when (serving.IsCancellationRequested)
            {
                // Test shutdown.
            }
        });

        try
        {
            await using var supervisor = new ChildProcessSupervisor(new SupervisorOptions
            {
                Name = "health-test",
                ExecutablePath = "/bin/sh",
                Arguments = ["-c", "sleep 30"],
                HealthUri = new Uri($"http://127.0.0.1:{port}/"),
                HealthInterval = TimeSpan.FromMilliseconds(50),
                StartupTimeout = TimeSpan.FromSeconds(5),
                MaxRestarts = 0,
            });

            await supervisor.StartAsync();
            Assert.Equal(SupervisorStatus.Running, supervisor.Status);
            await supervisor.StopAsync();
        }
        finally
        {
            serving.Cancel();
            listener.Stop();
            try
            {
                await server;
            }
            catch
            {
                // Best-effort test cleanup.
            }
        }
    }

    [Fact]
    public async Task MissingExecutableSurfacesStartFailure()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var supervisor = new ChildProcessSupervisor(new SupervisorOptions
        {
            Name = "missing-test",
            ExecutablePath = "/definitely/not/a/tqsdk/executable",
            RestartDelay = TimeSpan.FromMilliseconds(20),
            MaxRestarts = 0,
        });

        await Assert.ThrowsAnyAsync<Exception>(() => supervisor.StartAsync());
        Assert.Equal(SupervisorStatus.Stopped, supervisor.Status);
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "tqsdk-supervisor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch
            {
                // Best effort.
            }
        }
    }
}
