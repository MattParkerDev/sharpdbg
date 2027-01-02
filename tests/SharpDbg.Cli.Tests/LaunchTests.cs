using AwesomeAssertions;
using SharpDbg.DapProtocol;
using SharpDbg.Cli.Tests.Helpers;

namespace SharpDbg.Cli.Tests;

public class LaunchTests(ITestOutputHelper testOutputHelper)
{
	[Fact]
	public async Task StopAtEntry_StopsInMainWithEntryReason()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "DebuggableConsoleApp", "debug", "DebuggableConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true)
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		stoppedEvent.ThreadId.Should().NotBeNull();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
		topFrame.Source?.Path.Should().EndWith("Program.cs");
	}

	// VS Code reports only the terminal shell's process id for runInTerminal; the program must still be found, attached to and resumed
	[Fact]
	public async Task IntegratedTerminal_ClientReportsOnlyTheShellProcessId_StopsAtEntry()
	{
		using var terminal = new VsCodeTerminal();
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper, terminal);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "DebuggableConsoleApp", "debug", "DebuggableConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true, console: "integratedTerminal")
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		host.GetTopStackFrame(stoppedEvent.ThreadId!.Value).Name.Should().Contain("Main");
	}

	// VS Code answers an external terminal's runInTerminal only when the terminal closes (Linux), which is after the program ended
	[Fact]
	public async Task ExternalTerminal_ClientAnswersWhenTheTerminalCloses_StopsAtEntry()
	{
		using var terminal = new VsCodeTerminal(answerWhenTheTerminalCloses: true);
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper, terminal);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "DebuggableConsoleApp", "debug", "DebuggableConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true, console: "externalTerminal")
			.WaitForInitializedEvent();
		// not the synchronous request: a debugger that waits for the runInTerminal response would never answer it
		var configurationDone = host.Connection.SendRequestAsync(new ConfigurationDoneArguments());

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		(await configurationDone).Should().NotBeOfType<DapError>();
	}

	[Fact]
	public async Task StopAtEntry_TopLevelStatementsEntrypointStopsInMainWithEntryReason()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "TopLevelStatementsConsoleApp", "debug", "TopLevelStatementsConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true)
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		stoppedEvent.ThreadId.Should().NotBeNull();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
		topFrame.Source?.Path.Should().EndWith("Program.cs");
		topFrame.Line.Should().Be(2);
		host
			.WithScopesRequest(topFrame.Id, out var scopesResponse)
			.WithVariablesRequest(scopesResponse.Scopes.Single().VariablesReference, out var variables);
		variables.Should().Contain(variable => variable.Name == "test");
	}

	[Fact]
	public async Task StopAtEntry_AsyncEntrypointStopsInMainWithEntryReason()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "AsyncEntryConsoleApp", "debug", "AsyncEntryConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true)
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		stoppedEvent.ThreadId.Should().NotBeNull();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
		topFrame.Source?.Path.Should().EndWith("Program.cs");
		topFrame.Line.Should().Be(5);
		host
			.WithScopesRequest(topFrame.Id, out var scopesResponse)
			.WithVariablesRequest(scopesResponse.Scopes.Single().VariablesReference, out var variables);
		variables.Should().Contain(variable => variable.Name == "test");
	}

	[Fact]
	public async Task StopAtEntry_AsyncTopLevelStatementsEntrypointStopsInMainWithEntryReason()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;
		var program = Path.JoinFromGitRoot("artifacts", "bin", "AsyncTopLevelStatementsConsoleApp", "debug", "AsyncTopLevelStatementsConsoleApp.dll");

		await host
			.WithInitializeRequest()
			.WithLaunchRequest(program, stopAtEntry: true, justMyCode: true)
			.WaitForInitializedEvent();
		host.WithConfigurationDoneRequest();

		var stoppedEvent = await host.WaitForStoppedEvent();
		stoppedEvent.Reason.Should().Be(StoppedEvent.ReasonValue.Entry);
		stoppedEvent.ThreadId.Should().NotBeNull();
		var topFrame = host.GetTopStackFrame(stoppedEvent.ThreadId!.Value);
		topFrame.Name.Should().Contain("Main");
		topFrame.Source?.Path.Should().EndWith("Program.cs");
		topFrame.Line.Should().Be(2);
		host
			.WithScopesRequest(topFrame.Id, out var scopesResponse)
			.WithVariablesRequest(scopesResponse.Scopes.Single().VariablesReference, out var variables);
		variables.Should().Contain(variable => variable.Name == "test");
	}
}
