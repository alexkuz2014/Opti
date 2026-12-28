using System.Runtime.InteropServices;
using Opti.Workflow.Sessions;
using Xunit.Abstractions;

namespace Opti.Tests;

/// <summary>Disposable explicitly authorized Windows CI only. No ordinary Opti resume task, no enabled
/// trigger, no task launch, no arbitrary names, and no cleanup on unconfirmed ownership.</summary>
public sealed class WindowsResumeTaskNativeSmokeTests(ITestOutputHelper output)
{
    [Fact]
    public void OptInOwnDisabledInertTaskRegistrationReadbackCleanup()
    {
        if (Environment.GetEnvironmentVariable("OPTI_RESUME_TASK_WINDOWS_SMOKE") != "1")
        {
            output.WriteLine("Native resume scheduler NOT RUN (requires isolated Windows x64 opt-in).");
            return;
        }
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The explicitly enabled scheduler fixture requires Windows x64.");
        var backend = ResumeTaskComBackend.InertFixture(Guid.NewGuid());
        var owner = WindowsResumeScheduler.CurrentIdentity();
        var xml = WindowsResumeScheduler.BuildXml(backend.ExactPath, owner, fixture: true);
        var before = backend.Read();
        Check(before, ResumeNativeState.Missing, "unique fixture absent before registration");
        bool requested = false;
        try
        {
            requested = true;
            Check(backend.Create(xml, owner.Sid), ResumeNativeState.Success, "create-only disabled fixture");
            var read = backend.Read();
            Check(read, ResumeNativeState.Success, "registered definition readback");
            Assert.True(read.Definition is { Enabled: false }, "Fixture must remain disabled.");
            Assert.Equal(ResumeTaskMismatch.None, WindowsResumeScheduler.Match(read.Definition!, backend.ExactPath, owner, fixture: true));
            Check(backend.Delete(read.Definition!), ResumeNativeState.Success, "delete exact unchanged inert fixture");
            Check(backend.Read(), ResumeNativeState.Missing, "verified absence after delete");
            requested = false;
            output.WriteLine("PASS: actual isolated own disabled no-trigger task create-only registration, exact COM readback, trusted identity, delete and verified absence. No task execution.");
        }
        finally
        {
            if (requested)
            {
                var remaining = backend.Read();
                if (remaining.State == ResumeNativeState.Success && remaining.Definition is { Enabled: false } entry &&
                    WindowsResumeScheduler.Match(entry, backend.ExactPath, owner, fixture: true) == ResumeTaskMismatch.None)
                {
                    var cleanup = backend.Delete(entry);
                    var final = backend.Read();
                    output.WriteLine($"Own inert fallback cleanup: {cleanup.State}; final={final.State}; nativeCode={final.Code:X8}.");
                }
                else output.WriteLine($"Own inert cleanup not confirmed (no unverified deletion): {remaining.State}; nativeCode={remaining.Code:X8}.");
            }
        }
        void Check(ResumeNativeReceipt receipt, ResumeNativeState expected, string phase)
        {
            output.WriteLine($"Resume task {phase}: {receipt.State}, phase={receipt.Phase}, nativeCode={receipt.Code:X8}.");
            Assert.True(receipt.State == expected, $"Unexpected fixed receipt for {phase}.");
        }
    }
}
