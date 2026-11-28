using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

public class LogpointTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string MyClassFilePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "MyClass.cs");

	private static List<string> LogpointOutput(DebugProtocolHost debugProtocolHost) => debugProtocolHost.ReceivedEvents.OfType<OutputEvent>()
		.Where(e => e.Category == OutputEvent.CategoryValue.Console && e.Output.Contains("Loaded '") is false && e.Output.StartsWith("-----") is false)
		.Select(e => e.Output)
		.ToList();

	[Fact]
	public async Task Logpoint_DoesNotStop_AndLogsTheMessageWithItsExpressionsFormatted()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();

		debugProtocolHost
			.WithBreakpointsRequest(MyClassFilePath,
				[
					new SharpDbgBreakpointRequest(11, LogMessage: "plain text } here"),
					new SharpDbgBreakpointRequest(12, LogMessage: "myInt={myInt} myParam={myParam}"),
					new SharpDbgBreakpointRequest(13, LogMessage: "name={_name} nq={_name,nq} enum={enumVar} struct={structVar}"),
					new SharpDbgBreakpointRequest(20, LogMessage: "list={_intList} count={_intList.Count} spaced={ myInt + 1 }"),
					new SharpDbgBreakpointRequest(22)
				], out var response)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		var stopInfo = stoppedEvent.ReadStopInfo();
		stopInfo.filePath.Should().EndWith("MyClass.cs");
		stopInfo.line.Should().Be(22);
		stoppedEvent.HitBreakpointIds.Should().Equal(response.Breakpoints[4].Id!.Value);

		LogpointOutput(debugProtocolHost).Should().Equal(
			"plain text } here\n",
			"myInt=4 myParam=13\n",
			"name=\"TestName\" nq=TestName enum=SecondValue struct={DebuggableConsoleApp.MyStruct}\n",
			"list=Count = 4 count=4 spaced=5\n");
	}

	[Theory]
	[InlineData("nosuchname", "The name 'nosuchname' does not exist in the current context")]
	[InlineData("int.Parse(\"x\")", "System.FormatException")]
	public async Task Logpoint_WithExpressionThatCannotBeEvaluated_LogsTheErrorInPlace(string expression, string expectedError)
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();

		debugProtocolHost
			.WithBreakpointsRequest(MyClassFilePath,
				[
					new SharpDbgBreakpointRequest(15, LogMessage: $"before {{{expression}}} after {{myInt}}"),
					new SharpDbgBreakpointRequest(22)
				])
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().line.Should().Be(22);

		var output = LogpointOutput(debugProtocolHost).Should().ContainSingle().Subject;
		output.Should().StartWith("before ").And.EndWith(" after 4\n").And.Contain(expectedError);
		// An exception thrown by the expression is its value, not an error
		if (expectedError.StartsWith("System.") is false) output.Should().StartWith($"before <Failed to evaluate '{expression}': '").And.EndWith("'> after 4\n");
	}

	[Fact]
	public async Task Logpoint_WithConditionThatCannotBeEvaluated_ReportsTheErrorAndLogsWithoutStopping()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();

		debugProtocolHost
			.WithBreakpointsRequest(MyClassFilePath,
				[
					new SharpDbgBreakpointRequest(15, Condition: "nosuchname > 1", HitCondition: "==5", LogMessage: "myInt={myInt}"),
					new SharpDbgBreakpointRequest(22)
				], out var response)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().line.Should().Be(22);
		stoppedEvent.HitBreakpointIds.Should().Equal(response.Breakpoints[1].Id!.Value);

		LogpointOutput(debugProtocolHost).Should().Equal("myInt=4\n");
		debugProtocolHost.ReceivedEvents.OfType<OutputEvent>()
			.Where(e => e.Category == OutputEvent.CategoryValue.Important)
			.Should().ContainSingle().Which.Output.Should().Contain("The condition was 'nosuchname > 1'");
	}

	[Fact]
	public async Task Logpoint_ReplacesTheSpecialTokens()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();

		debugProtocolHost
			.WithBreakpointsRequest(MyClassFilePath,
				[
					new SharpDbgBreakpointRequest(15, LogMessage: "$FUNCTION|$CALLER|$TID|$TNAME|$PID|$PNAME|$FILEPOS|$HITCOUNT|$HITCOUNTX|$FOO|$function|$$|end$"),
					new SharpDbgBreakpointRequest(22, HitCondition: "==2")
				])
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().line.Should().Be(22);

		var threadId = stoppedEvent.ThreadId!.Value;
		var processPath = p2.MainModule!.FileName;
		LogpointOutput(debugProtocolHost).Should().Equal(
			$"DebuggableConsoleApp.MyClass.MyMethod|void DebuggableConsoleApp.Program.Main(string[] args)|{threadId}|<No Thread Name>|{p2.Id}|{processPath}|{MyClassFilePath}:15|1|1X|$FOO|$function|$$|end$\n",
			$"DebuggableConsoleApp.MyClass.MyMethod|void DebuggableConsoleApp.Program.Main(string[] args)|{threadId}|<No Thread Name>|{p2.Id}|{processPath}|{MyClassFilePath}:15|2|2X|$FOO|$function|$$|end$\n");
	}

	[Fact]
	public async Task Logpoint_WithConditionAndHitCondition_LogsOnlyWhenBothHold()
	{
		var startSuspended = true;
		var hitConditionFilePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "HitConditionClass.cs");
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();

		debugProtocolHost
			.WithBreakpointsRequest(hitConditionFilePath, [new SharpDbgBreakpointRequest(10, Condition: "_count % 2 == 0", HitCondition: ">=2", LogMessage: "count={_count} hit=$HITCOUNT")])
			// MyMethod runs before HitConditionClass.Test in each iteration, so by its 7th call _count has reached 6
			.WithBreakpointsRequest(MyClassFilePath, [new SharpDbgBreakpointRequest(22, HitCondition: "==7")])
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().filePath.Should().EndWith("MyClass.cs");

		// $HITCOUNT counts only the hits where the condition holds: _count 2, 4, 6. The hit condition skips the first
		LogpointOutput(debugProtocolHost).Should().Equal("count=4 hit=2\n", "count=6 hit=3\n");
	}

	[Fact]
	public async Task StepOver_CallHittingLogpoint_LogsAndStillCompletesTheStep()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();

		var file = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "StepOverConditionalBreakpointClass.cs");
		debugProtocolHost
			.WithBreakpointsRequest(file, [new SharpDbgBreakpointRequest(8), new SharpDbgBreakpointRequest(14, LogMessage: "in Add value={value}")])
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().line.Should().Be(8);
		LogpointOutput(debugProtocolHost).Should().BeEmpty();

		debugProtocolHost.WithStepOverRequest(stoppedEvent.ThreadId!.Value);
		var stepStop = await debugProtocolHost.WaitForStoppedEvent();
		stepStop.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		var stopInfo = stepStop.ReadStopInfo();
		stopInfo.filePath.Should().EndWith("StepOverConditionalBreakpointClass.cs");
		stopInfo.line.Should().Be(9);
		LogpointOutput(debugProtocolHost).Should().Equal("in Add value=1\n");
	}

	// The step's StepComplete is queued behind the logpoint's breakpoint hit, so evaluating the call must not deliver it mid-evaluation
	[Fact]
	public async Task StepOver_OntoLogpoint_LogsBeforeTheStepStops()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();

		debugProtocolHost
			.WithBreakpointsRequest(MyClassFilePath,
				[
					new SharpDbgBreakpointRequest(20),
					new SharpDbgBreakpointRequest(21, LogMessage: "myInt={myInt} call={myInt.ToString()} hit=$HITCOUNT")
				])
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().line.Should().Be(20);
		LogpointOutput(debugProtocolHost).Should().BeEmpty();

		debugProtocolHost.WithStepOverRequest(stoppedEvent.ThreadId!.Value);
		var stepStop = await debugProtocolHost.WaitForStoppedEvent();
		stepStop.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		stepStop.ReadStopInfo().line.Should().Be(21);
		LogpointOutput(debugProtocolHost).Should().Equal("myInt=4 call=\"4\" hit=1\n");
	}
}
