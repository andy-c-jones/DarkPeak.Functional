using System.Diagnostics;
using System.Runtime.InteropServices;
using DarkPeak.Functional.Storage.Local;

namespace DarkPeak.Functional.Storage.Tests;

/// <summary>
/// The local store shared by separate processes, which the in-process races cannot show: each process has its own
/// runtime, so the only thing that makes a winner is the file system.
/// </summary>
public sealed class LocalObjectStoreCrossProcessShould
{
    private const int Workers = 4;
    private const int Keys = 150;

    private static readonly string WorkerPath = Path.Combine(AppContext.BaseDirectory, "DarkPeak.Functional.Storage.Tests.Worker.dll");

    // The dotnet host that runs this test, so the worker uses the same runtime.
    private static string DotnetHost()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } fromSdk && File.Exists(fromSdk))
        {
            return fromSdk;
        }

        var runtime = RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(Path.Combine(runtime, "..", "..", ".."));
        var host = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return File.Exists(host) ? host : "dotnet";
    }

    private static Process Start(params string[] arguments)
    {
        var info = new ProcessStartInfo(DotnetHost())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(WorkerPath);
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("The worker process did not start.");
    }

    private static async Task<(int ExitCode, string[] Lines, string Error)> FinishAsync(Process process)
    {
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await error);
    }

    [Test]
    [Arguments("default")]
    [Arguments("hardlink")]
    public async Task Pick_exactly_one_winner_for_every_key_when_separate_processes_create_it_at_once(string publish)
    {
        using var root = new TempRoot();
        var barrier = Path.Combine(root.Path, "go");
        Directory.CreateDirectory(root.Path);
        var processes = Enumerable.Range(1, Workers)
            .Select(worker => Start("race", root.Path, worker.ToString(), Keys.ToString(), barrier, publish))
            .ToArray();
        try
        {
            // Every process has started and is waiting, so the first writes of all of them begin together.
            await Task.Delay(TimeSpan.FromSeconds(1));
            await File.WriteAllBytesAsync(barrier, [1]);
            var results = await Task.WhenAll(processes.Select(FinishAsync));

            foreach (var result in results)
            {
                await Assert.That(result.ExitCode).IsEqualTo(0).Because(result.Error);
            }

            var lines = results.SelectMany((result, worker) => result.Lines.Select(line => (Worker: worker + 1, Fields: line.Split(' ', 3)))).ToArray();
            await Assert.That(lines.Length).IsEqualTo(Workers * Keys);
            await Assert.That(lines.Where(l => l.Fields[1] == "error").Select(l => l.Fields[2]).ToArray()).IsEmpty();

            var store = new LocalObjectStore(root.Path);
            foreach (var index in Enumerable.Range(0, Keys))
            {
                var attempts = lines.Where(l => l.Fields[0] == index.ToString()).ToArray();
                var winners = attempts.Where(l => l.Fields[1] == "success").ToArray();
                await Assert.That(attempts.Length).IsEqualTo(Workers);
                await Assert.That(winners.Length).IsEqualTo(1);
                await Assert.That(attempts.Count(l => l.Fields[1] == "conflict")).IsEqualTo(Workers - 1);

                var content = await store.OpenReadAsync(StorageKey.Parse($"race/{index}").GetValueOrThrow());
                var stored = await Shared.ContractStreams.ReadAllAsync(((Success<ObjectContent, Error>)content).Value.Stream);
                await ((Success<ObjectContent, Error>)content).Value.DisposeAsync();
                await Assert.That(stored.Length).IsEqualTo(2000 + index);
                await Assert.That(stored.All(b => b == winners[0].Worker)).IsTrue();
            }

            await Assert.That(root.StagingFiles()).IsEmpty();
        }
        finally
        {
            foreach (var process in processes.Where(p => !p.HasExited))
            {
                process.Kill(entireProcessTree: true);
            }

            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    [Test]
    public async Task Publish_nothing_when_a_writer_process_is_killed_in_the_middle_of_an_upload()
    {
        using var root = new TempRoot();
        var signal = Path.Combine(root.Path, "signal");
        var key = StorageKey.Parse("killed/while/uploading").GetValueOrThrow();
        using var process = Start("hang", root.Path, key.Value, signal);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (!File.Exists(signal))
            {
                await Task.Delay(20, timeout.Token);
            }
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }

        var store = new LocalObjectStore(root.Path);
        await Assert.That((await store.FindAsync(key)) is Success<Option<ObjectInfo>, Error>(var found) && found.IsNone).IsTrue();
        await Assert.That(Directory.Exists(root.Objects) ? Directory.GetFileSystemEntries(root.Objects, "*", SearchOption.AllDirectories) : []).IsEmpty();
        await Assert.That(root.StagingFiles().Length).IsEqualTo(1);

        // The next store that writes sweeps the leftover once it is old enough, and the key is free to use.
        var sweeping = new LocalObjectStore(new LocalObjectStoreOptions { RootPath = root.Path, StaleStagingAge = TimeSpan.Zero });
        var written = await sweeping.PutAsync(key, new MemoryStream([1, 2, 3]), WriteMode.CreateOnly);
        await Assert.That(written is Success<Unit, Error>).IsTrue();
        await Assert.That(root.StagingFiles()).IsEmpty();
    }
}
