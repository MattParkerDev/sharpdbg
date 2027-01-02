using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class TerminateTests(ITestOutputHelper testOutputHelper)
{
	// A client ends the session when it gets 'terminated': VS Code's Stop sends terminate first and waits for it
	[Fact]
	public async Task Terminate_RunningDebuggee_SendsTerminatedEvent()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "DebuggableConsoleApp", "debug", "DebuggableConsoleApp.dll");
		var gotoFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "GotoClass.cs");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: false, justMyCode: true)
			.WaitForInitializedEvent();
		host
			.WithBreakpointsRequest([8], gotoFile)
			.WithConfigurationDoneRequest();
		var stop = await host.WaitForStoppedEvent();
		host
			.WithClearBreakpointsRequest(gotoFile)
			.WithContinueRequest(stop.ThreadId!.Value);

		host.SendRequestSync(new TerminateArguments());

		var terminated = await host.WaitForEvent<TerminatedEvent>(timeout: TimeSpan.FromSeconds(10));
		terminated.Should().NotBeNull();
	}
}
