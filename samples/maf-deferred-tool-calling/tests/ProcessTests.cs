using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Agentstration.DeferredToolCalling.Poc.Tests;

[TestClass]
public sealed class ProcessTests
{
    [TestMethod]
    public async Task KillAfterPersistenceThenExecuteAndResumeInIndependentProcesses()
    {
        var directory = Directory.CreateTempSubdirectory("deferred-tool-poc-");
        var path = Path.Combine(directory.FullName, "checkpoint.json");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        try
        {
            using var initial = StartProcess("start", path, "--hold-after-save");
            try
            {
                var line = await initial.StandardOutput.ReadLineAsync(token);
                while (line is not null && !line.StartsWith("checkpoint waiting", StringComparison.Ordinal))
                {
                    line = await initial.StandardOutput.ReadLineAsync(token);
                }

                Assert.IsNotNull(line, await ReadErrorIfExitedAsync(initial, token));
                Assert.IsTrue(File.Exists(path));
                Assert.IsFalse(initial.HasExited);
            }
            finally
            {
                if (!initial.HasExited)
                {
                    initial.Kill();
                    await initial.WaitForExitAsync(CancellationToken.None);
                }
            }

            var early = await RunProcessAsync(token, "resume", path);
            Assert.AreEqual(1, early.Code);
            StringAssert.Contains(early.Error, "whole tool-call batch");
            Assert.DoesNotContain("model.in", early.Output);

            var executed = await RunProcessAsync(token, "execute", path, "deferred-1");
            Assert.AreEqual(0, executed.Code, executed.Error);
            StringAssert.Contains(executed.Output, "tool.outcome deferred-1 succeeded");
            Assert.DoesNotContain("model.in", executed.Output);
            var readyJson = await File.ReadAllTextAsync(path, token);

            var duplicate = await RunProcessAsync(token, "execute", path, "deferred-1");
            Assert.AreEqual(0, duplicate.Code, duplicate.Error);
            Assert.DoesNotContain("tool.outcome", duplicate.Output);
            Assert.AreEqual(readyJson, await File.ReadAllTextAsync(path, token));
            var conflict = await RunProcessAsync(token, "record", path, "deferred-1", "error", "conflict");
            Assert.AreEqual(1, conflict.Code);
            StringAssert.Contains(conflict.Error, "different outcome");
            Assert.AreEqual(readyJson, await File.ReadAllTextAsync(path, token));

            var resumed = await RunProcessAsync(token, "resume", path);
            Assert.AreEqual(0, resumed.Code, resumed.Error);
            StringAssert.Contains(resumed.Output, "call execute_long_running_task/deferred-1, result deferred-1");
            StringAssert.Contains(resumed.Output, "checkpoint complete immediate=1");
            StringAssert.Contains(resumed.Output, "final CTX-42 COMPLETED-job-42");
            var completeJson = await File.ReadAllTextAsync(path, token);

            var repeated = await RunProcessAsync(token, "resume", path);
            Assert.AreEqual(0, repeated.Code, repeated.Error);
            Assert.DoesNotContain("model.in", repeated.Output);
            Assert.AreEqual(completeJson, await File.ReadAllTextAsync(path, token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    public TestContext TestContext { get; set; }

    private static async Task<string> ReadErrorIfExitedAsync(Process process, CancellationToken token) =>
        process.HasExited ? await process.StandardError.ReadToEndAsync(token) : "";

    private static async Task<(int Code, string Output, string Error)> RunProcessAsync(CancellationToken token, params string[] args)
    {
        using var process = StartProcess(args);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            return (process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static Process StartProcess(params string[] args)
    {
        var assembly = typeof(ProcessTests).Assembly.Location;
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[]
        {
            "exec", "--runtimeconfig", Path.ChangeExtension(assembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(assembly, ".deps.json"), typeof(DeferredAgent).Assembly.Location
        }.Concat(args))
        {
            info.ArgumentList.Add(arg);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("Failed to start the POC process.");
    }
}
