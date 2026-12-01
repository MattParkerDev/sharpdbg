using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class PauseTests(ITestOutputHelper testOutputHelper)
{
	[Fact]
	public async Task Pause_RespondsThenReportsAPauseStop()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		var gotoFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "GotoClass.cs");
		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();
		debugProtocolHost
			.WithBreakpointsRequest([8], gotoFile)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		// Stop once first, so the process has finished starting and has threads to pause
		var breakpointStop = await debugProtocolHost.WaitForStoppedEvent();
		debugProtocolHost
			.WithClearBreakpointsRequest(gotoFile)
			.WithContinueRequest(breakpointStop.ThreadId!.Value);

		var (result, pauseStop) = await debugProtocolHost.SendRequestAndWaitForStop(new PauseArguments { ThreadId = breakpointStop.ThreadId.Value });
		(result is DapError error ? error.Message : null).Should().BeNull();
		pauseStop.Reason.Should().Be(StoppedEvent.ReasonValue.Pause);
	}
}
