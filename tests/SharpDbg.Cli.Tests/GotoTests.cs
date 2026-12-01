using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class GotoTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string GotoFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "GotoClass.cs");
	private static readonly string ProgramFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "Program.cs");

	[Fact]
	public async Task GotoTargets_ReturnTheFirstSequencePointOnTheLineEndingAfterTheColumn()
	{
		var (debugProtocolHost, disposable, _) = await StopAtLine8();
		using var __ = disposable;
		using var assertionScope = new AssertionScope();

		AssertTarget(GotoTargets(debugProtocolHost, 7, 1), "GotoClass.Test(", 7, 3, 7, 19);
		AssertTarget(GotoTargets(debugProtocolHost, 7, 13), "GotoClass.Test(", 7, 3, 7, 19);
		AssertTarget(GotoTargets(debugProtocolHost, 6, 1), "GotoClass.Test(", 6, 2, 6, 3);
		// The three statements of the for loop's header
		AssertTarget(GotoTargets(debugProtocolHost, 12, 1), "GotoClass.Test(", 12, 8, 12, 17);
		AssertTarget(GotoTargets(debugProtocolHost, 12, 23), "GotoClass.Test(", 12, 19, 12, 24);
		AssertTarget(GotoTargets(debugProtocolHost, 12, 27), "GotoClass.Test(", 12, 26, 12, 29);
		AssertTarget(GotoTargets(debugProtocolHost, 13, 3), "GotoClass.Test(", 13, 3, 13, 4);
		// Targets are found from the location alone, not from where the thread is stopped
		AssertTarget(GotoTargets(debugProtocolHost, 21, 1), "GotoClass.Helper(int", 21, 3, 21, 20);
		AssertTarget(GotoTargets(debugProtocolHost, 24, 4, ProgramFile), "Program.Main(string[]", 24, 4, 24, 25);

		// Each request gets new ids
		var first = TargetId(GotoTargets(debugProtocolHost, 8, 3));
		var second = TargetId(GotoTargets(debugProtocolHost, 8, 3));
		second.Should().NotBe(first);
	}

	[Fact]
	public async Task GotoTargets_NoCodeAtTheLocation_Fails()
	{
		var (debugProtocolHost, disposable, _) = await StopAtLine8();
		using var __ = disposable;
		using var assertionScope = new AssertionScope();

		GotoTargets(debugProtocolHost, 10, 1).ShouldBeError("line 10 is blank");
		GotoTargets(debugProtocolHost, 5, 1).ShouldBeError("line 5 is the method's signature");
		GotoTargets(debugProtocolHost, 7, 27).ShouldBeError("the column is past the line's last statement");
		GotoTargets(debugProtocolHost, 13, 4).ShouldBeError("the column is past the brace");
		GotoTargets(debugProtocolHost, 3, 1, Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "DoesNotExist.cs")).ShouldBeError();
	}

	[Fact]
	public async Task Goto_Forward_SkipsTheCodeInBetween()
	{
		var (debugProtocolHost, disposable, threadId) = await StopAtLine8();
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		var gotoStop = await Goto(debugProtocolHost, threadId, 11);
		gotoStop.Reason.Should().Be(StoppedEvent.ReasonValue.Goto);
		gotoStop.ThreadId.Should().Be(threadId);
		gotoStop.AllThreadsStopped.Should().BeTrue();
		AssertTopFrame(debugProtocolHost, threadId, 11, 3);
		Evaluate(debugProtocolHost, threadId, "counter").Should().Be("0");

		var stepStop = await debugProtocolHost.WithStepOverRequest(threadId).WaitForStoppedEvent();
		stepStop.Reason.Should().Be(StoppedEvent.ReasonValue.Step);
		stepStop.ReadStopInfo().line.Should().Be(12);
		Evaluate(debugProtocolHost, threadId, "counter").Should().Be("100");
	}

	[Fact]
	public async Task Goto_AnotherFunction_FailsAndStaysStopped()
	{
		var (debugProtocolHost, disposable, threadId) = await StopAtLine8();
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		var helper = GotoRequest(debugProtocolHost, threadId, TargetId(GotoTargets(debugProtocolHost, 21, 1)));
		(Error(helper)?.Message).Should().Contain("cannot be set to another function");

		var callerFrame = GotoRequest(debugProtocolHost, threadId, TargetId(GotoTargets(debugProtocolHost, 24, 4, ProgramFile)));
		(Error(callerFrame)?.Message).Should().Contain("cannot be set to another function");

		// A thread with no managed frames, e.g. the finalizer thread waiting in the runtime
		var noManagedFrames = debugProtocolHost.SendRequestSync(new ThreadsArguments()).Threads
			.Where(t => t.Id != threadId)
			.First(t => debugProtocolHost.SendRequest(new StackTraceArguments { ThreadId = t.Id }) is StackTraceResponse { StackFrames.Count: 0 }).Id;
		var onOtherThread = GotoRequest(debugProtocolHost, noManagedFrames, TargetId(GotoTargets(debugProtocolHost, 11, 3)));
		(Error(onOtherThread)?.Message).Should().Contain("not stopped in managed code");

		// Still at line 8 (vsdbg cannot give a stack trace until the next stop)
		(await debugProtocolHost.WithStepOverRequest(threadId).WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(9);
		Evaluate(debugProtocolHost, threadId, "counter").Should().Be("1");
	}

	// Targets are only valid until the debuggee next runs or a goto is done
	[Fact]
	public async Task Goto_TargetFromBeforeTheLastStop_Fails()
	{
		var (debugProtocolHost, disposable, threadId) = await StopAtLine8();
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		var beforeStep = TargetId(GotoTargets(debugProtocolHost, 11, 3));
		await debugProtocolHost.WithStepOverRequest(threadId).WaitForStoppedEvent();
		GotoRequest(debugProtocolHost, threadId, beforeStep).ShouldBeError();

		var first = TargetId(GotoTargets(debugProtocolHost, 16, 3));
		var second = TargetId(GotoTargets(debugProtocolHost, 11, 3));
		GotoRequest(debugProtocolHost, threadId, first).ShouldBeResponse();
		await debugProtocolHost.WaitForStoppedEvent();
		GotoRequest(debugProtocolHost, threadId, second).ShouldBeError();
		AssertTopFrame(debugProtocolHost, threadId, 16, 3);
	}

	private async Task<(DebugProtocolHost, IDisposable, int ThreadId)> StopAtLine8()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		var disposable = new CompositeDisposable(debugProtocolHost, new ProcessKiller(p2), adapter);

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();
		debugProtocolHost
			.WithBreakpointsRequest([8], GotoFile)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		stoppedEvent.ReadStopInfo().Should().Be((GotoFile, 8, 3));
		debugProtocolHost.WithClearBreakpointsRequest(GotoFile);
		return (debugProtocolHost, disposable, stoppedEvent.ThreadId!.Value);
	}

	private static DapResult<GotoTargetsResponse> GotoTargets(DebugProtocolHost debugProtocolHost, int line, int column, string? filePath = null) =>
		debugProtocolHost.SendRequest(new GotoTargetsArguments { Source = new Source { Path = filePath ?? GotoFile }, Line = line, Column = column });

	private static int TargetId(DapResult<GotoTargetsResponse> result) => result.ShouldBeResponse().Targets.Should().ContainSingle().Which.Id;

	private static DapResult<GotoResponse> GotoRequest(DebugProtocolHost debugProtocolHost, int threadId, int targetId) =>
		debugProtocolHost.SendRequest(new GotoArguments { ThreadId = threadId, TargetId = targetId });

	private static async Task<StoppedEvent> Goto(DebugProtocolHost debugProtocolHost, int threadId, int line, int column = 3)
	{
		var targetId = TargetId(GotoTargets(debugProtocolHost, line, column));
		var (result, stop) = await debugProtocolHost.SendRequestAndWaitForStop(new GotoArguments { ThreadId = threadId, TargetId = targetId });
		result.ShouldBeResponse();
		return stop;
	}

	private static void AssertTarget(DapResult<GotoTargetsResponse> result, string method, int line, int column, int endLine, int endColumn)
	{
		var target = result.ShouldBeResponse().Targets.Should().ContainSingle().Which;
		target.Label.Should().StartWith("DebuggableConsoleApp.dll!DebuggableConsoleApp.").And.Contain(method);
		target.Line.Should().Be(line);
		target.Column.Should().Be(column);
		target.EndLine.Should().Be(endLine);
		target.EndColumn.Should().Be(endColumn);
	}

	private static void AssertTopFrame(DebugProtocolHost debugProtocolHost, int threadId, int line, int column)
	{
		var frame = debugProtocolHost.GetTopStackFrame(threadId);
		frame.Line.Should().Be(line);
		frame.Column.Should().Be(column);
	}

	private static string Evaluate(DebugProtocolHost debugProtocolHost, int threadId, string expression) =>
		debugProtocolHost.Evaluate(debugProtocolHost.GetTopStackFrame(threadId).Id, expression).Result;

	private static DapError? Error<T>(DapResult<T> result) => result switch { DapError error => error, _ => null };

	private sealed class CompositeDisposable(params IDisposable[] disposables) : IDisposable
	{
		public void Dispose()
		{
			foreach (var disposable in disposables) disposable.Dispose();
		}
	}
}

file static class DapResultAssertions
{
	public static T ShouldBeResponse<T>(this DapResult<T> result) => result switch
	{
		DapError error => throw new AwesomeAssertions.Execution.AssertionFailedException($"Expected a response, but got error '{error.Message}'"),
		T response => response,
		_ => throw new AwesomeAssertions.Execution.AssertionFailedException("Expected a response, but got nothing")
	};

	public static void ShouldBeError<T>(this DapResult<T> result, string because = "")
	{
		if (result is not DapError) AwesomeAssertions.Execution.AssertionChain.GetOrCreate().FailWith($"Expected an error {because}, but got a response");
	}
}
