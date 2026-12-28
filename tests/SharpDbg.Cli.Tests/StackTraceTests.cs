using AwesomeAssertions;
using SharpDbg.DapProtocol;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;

namespace SharpDbg.Cli.Tests;

public class StackTraceTests(ITestOutputHelper testOutputHelper)
{
	[Fact]
	public async Task StackTraceRequest_ReturnsFrames()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;


		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id, justMyCode: true)
			.WaitForInitializedEvent();
		debugProtocolHost.SendRequestSync(new SetExceptionBreakpointsArguments { Filters = [], FilterOptions = [new() { FilterId = "all" }, new() { FilterId = "user-unhandled" }] });
		var breakpointedFilePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "ClassWithBclCall.cs");
		debugProtocolHost
			.WithBreakpointsRequest([12], breakpointedFilePath)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		var stopInfo = stoppedEvent.ReadStopInfo();
		stopInfo.filePath.Should().EndWith("ClassWithBclCall.cs");
		stopInfo.line.Should().Be(12);

		// TODO: Handle formatting generic methods (and fully qualifying them), e.g. System.Linq.dll!System.Linq.Enumerable.RangeSelectIterator<int, int>.Fill() instead of System.Linq.dll!RangeSelectIterator`2.Fill()
		List<StackFrame> expectedStackFrames =
		[
			new() { Id = 1, Column = 3, EndColumn =   16, Line = 12, EndLine =   12, Name = "DebuggableConsoleApp.dll!DebuggableConsoleApp.ClassWithBclCall.Selector(int x)",   Source = new Source { Name = "ClassWithBclCall.cs", SourceReference = 0, Path = breakpointedFilePath } },
			new() { Id = 2, Column = 0, EndColumn = null, Line =  0, EndLine = null, Name = "System.Linq.dll!System.Linq.Enumerable.RangeSelectIterator<int, int>.Fill(System.Span<int> results, int start, System.Func<int, int> func)",    Source = null, PresentationHint = StackFrame.PresentationHintValue.Subtle },
			new() { Id = 3, Column = 0, EndColumn = null, Line =  0, EndLine = null, Name = "System.Linq.dll!System.Linq.Enumerable.RangeSelectIterator<int, int>.ToArray()",   Source = null, PresentationHint = StackFrame.PresentationHintValue.Subtle },
			new() { Id = 4, Column = 3, EndColumn =   65, Line =  7, EndLine =    7, Name = "DebuggableConsoleApp.dll!DebuggableConsoleApp.ClassWithBclCall.Test(int myParam)", Source = new Source { Name = "ClassWithBclCall.cs", SourceReference = 0, Path = breakpointedFilePath } },
			new() { Id = 5, Column = 4, EndColumn =   29, Line = 31, EndLine =   31, Name = "DebuggableConsoleApp.dll!DebuggableConsoleApp.Program.Main(string[] args)",        Source = new Source { Name = "Program.cs",          SourceReference = 0, Path = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "Program.cs") } },
			// TODO: Return internal frames (thread.ActiveInternalFrames)
			//new() { Id = 1005, Column = 0, EndColumn = null,  Line =  0, EndLine = null, Name = "[Native to Managed Transition]", Source = null, PresentationHint = StackFrame.PresentationHintValue.Subtle }
		];

		debugProtocolHost.WithStackTraceRequest(stoppedEvent.ThreadId!.Value, out var stackTraceResponse, null);
		stackTraceResponse.StackFrames.Count.Should().Be(expectedStackFrames.Count);
		stackTraceResponse.StackFrames.Should().BeEquivalentTo(expectedStackFrames, options => options.WithStrictOrdering().Excluding(s => s.Source!.Checksums).Excluding(s => s.InstructionPointerReference).Excluding(s => s.AdditionalProperties));
		stackTraceResponse.StackFrames.Select(f => f.IsResolved).Should().Equal(true, false, false, true, true);
		// Since JMC is enabled, we never decompile, as well as to resolve a frame, we need to send a ResolveStackFrameRequest, so all frames should have null decompiledSourceInfo
		stackTraceResponse.StackFrames.Should().AllSatisfy(frame => frame.DecompiledSourceInfo.Should().BeNull());

		var breakpointedFilePath2 = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "MyClassContainingAnotherClass.cs");
		var stoppedEvent2 = await debugProtocolHost
			.WithBreakpointsRequest([], breakpointedFilePath)
			.WithBreakpointsRequest([19], breakpointedFilePath2)
			.WithContinueRequest()
			.WaitForStoppedEvent();

		var stopInfo2 = stoppedEvent2.ReadStopInfo();
		stopInfo2.filePath.Should().EndWith("MyClassContainingAnotherClass.cs");
		stopInfo2.line.Should().Be(19);

		List<StackFrame> expectedStackFrames2 =
		[
			new() { Id = 1, Column = 4, EndColumn =   5, Line = 19, EndLine = 19, Name = "DebuggableConsoleApp.dll!DebuggableConsoleApp.MyGenericClassContainingAnotherGenericClass<int, string>.MyNestedGenericClass<double, bool>.Test()", Source = new Source { Name = "MyClassContainingAnotherClass.cs", SourceReference = 0, Path = breakpointedFilePath2 } },
			new() { Id = 2, Column = 4, EndColumn = 103, Line = 35, EndLine = 35, Name = "DebuggableConsoleApp.dll!DebuggableConsoleApp.Program.Main(string[] args)", Source = new Source { Name = "Program.cs", SourceReference = 0, Path = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "Program.cs") } },
		];

		debugProtocolHost.WithStackTraceRequest(stoppedEvent2.ThreadId!.Value, out var stackTraceResponse2, null);
		stackTraceResponse2.StackFrames.Count.Should().Be(expectedStackFrames2.Count);
		stackTraceResponse2.StackFrames.Should().BeEquivalentTo(expectedStackFrames2, options => options.WithStrictOrdering().Excluding(s => s.Source!.Checksums).Excluding(s => s.InstructionPointerReference).Excluding(s => s.AdditionalProperties));

		var breakpointedFilePath3 = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "Namespace1", "AnotherClass.cs");
		var stoppedEvent3 = await debugProtocolHost
			.WithBreakpointsRequest([], breakpointedFilePath2)
			.WithBreakpointsRequest([20], breakpointedFilePath3)
			.WithContinueRequest()
			.WaitForStoppedEvent();

		var stopInfo3 = stoppedEvent3.ReadStopInfo();
		stopInfo3.filePath.Should().EndWith("AnotherClass.cs");
		stopInfo3.line.Should().Be(20);

		debugProtocolHost.WithStackTraceRequest(stoppedEvent3.ThreadId!.Value, out var stackTraceResponse3, null);
		var userFrameNames = stackTraceResponse3.StackFrames
			.Select(frame => frame.Name)
			.Where(name => name.StartsWith("DebuggableConsoleApp.dll!"))
			.ToList();
		userFrameNames.Should().Contain("DebuggableConsoleApp.dll!DebuggableConsoleApp.Namespace1.AnotherClass.AnotherMethodAsync()");
		userFrameNames.Should().Contain("DebuggableConsoleApp.dll!DebuggableConsoleApp.MyAsyncClass.MyMethodAsync(int myParam)");
		userFrameNames.Should().NotContain(name => name.Contains("MoveNext"));

	}

	[Fact]
	public async Task StackTraceRequest_AppendsSyntheticAsyncCallerFrames()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, process) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(process);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(process.Id, justMyCode: true)
			.WaitForInitializedEvent();
		var filePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "AsyncStackTraceClass.cs");
		debugProtocolHost
			.WithBreakpointsRequest([20], filePath)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(process.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		debugProtocolHost.WithStackTraceRequest(stoppedEvent.ThreadId!.Value, out var stackTraceResponse, null);

		stackTraceResponse.StackFrames.TakeLast(2).Select(frame => frame.Name).Should().Equal(
			"DebuggableConsoleApp.dll!DebuggableConsoleApp.AsyncStackTraceClass.MiddleAsync()",
			"DebuggableConsoleApp.dll!DebuggableConsoleApp.AsyncStackTraceClass.TestAsync()");
		stackTraceResponse.StackFrames.TakeLast(2).Select(frame => frame.Line).Should().Equal(13, 7);

		var syntheticMiddleFrame = stackTraceResponse.StackFrames[^2];
		debugProtocolHost.WithScopesRequest(syntheticMiddleFrame.Id, out var scopesResponse);
		debugProtocolHost.WithVariablesRequest(scopesResponse.Scopes.Single().VariablesReference, out var variables);
		variables.Should().Contain(variable => variable.Name == "middleValue" && variable.Value == "17");
	}

	[Fact]
	public async Task ResolveStackFrameRequest_DecompilesUnresolvedFrame()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, process) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		using var _ = adapter;
		using var __ = new ProcessKiller(process);
		using var ___ = debugProtocolHost;

		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(process.Id, justMyCode: false)
			.WaitForInitializedEvent();
		var breakpointedFilePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "ClassWithBclCall.cs");
		debugProtocolHost
			.WithBreakpointsRequest([12], breakpointedFilePath)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(process.Id, startSuspended);

		var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
		debugProtocolHost.WithStackTraceRequest(stoppedEvent.ThreadId!.Value, out var stackTraceResponse, null);
		var unresolvedFrame = stackTraceResponse.StackFrames.First(frame => frame.Name.StartsWith("System.Linq.dll!"));
		unresolvedFrame.IsResolved.Should().BeFalse();
		unresolvedFrame.DecompiledSourceInfo.Should().BeNull();

		var response = debugProtocolHost.SendRequestSync(new ResolveStackFrameArguments { StackFrameId = unresolvedFrame.Id });

		response.StackFrame.Id.Should().Be(unresolvedFrame.Id);
		response.StackFrame.IsResolved.Should().BeTrue();
		response.StackFrame.PresentationHint.Should().Be(StackFrame.PresentationHintValue.Subtle);
		response.StackFrame.Source!.Path.Should().EndWith(".cs");
		response.StackFrame.Line.Should().BeGreaterThan(0);
		var decompiledSourceInfo = response.StackFrame.DecompiledSourceInfo;
		decompiledSourceInfo.Should().NotBeNull();
		decompiledSourceInfo.TypeFullName.Should().Be("System.Linq.Enumerable+RangeSelectIterator`2");
		decompiledSourceInfo.Assembly.AssemblyPath.Should().EndWith("System.Linq.dll");
		decompiledSourceInfo.CallingUserCodeAssemblyPath.Should().EndWith("DebuggableConsoleApp.dll");
	}

	// In optimized code the address a call returns to is often the start of the next statement, which a caller frame must not show
	[Fact]
	public async Task StackTraceRequest_InOptimizedCode_ShowsTheCallAndItsLocals_NotTheNextStatement()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended, DebuggableProcessHelper.RuntimeAsyncConsoleApp);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		var filePath = Path.JoinFromGitRoot("tests", "RuntimeAsyncOptimizedLib", "OptimizedCallsClass.cs");
		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id, justMyCode: false)
			.WaitForInitializedEvent();
		debugProtocolHost
			.WithBreakpointsRequest([27, 46], filePath)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		var stop = await debugProtocolHost.WaitForStoppedEvent();
		var threadId = stop.ThreadId!.Value;
		Lines().Should().Equal(("Inner", 46), ("CallsTwice", 26), ("Test", 14));

		// The top frame stops exactly at the start of a statement, and stays there
		await debugProtocolHost.WithContinueRequest().WaitForStoppedEvent();
		Lines().Should().Equal(("CallsTwice", 27), ("Test", 14));

		// A call that ends its method
		await debugProtocolHost.WithContinueRequest().WaitForStoppedEvent();
		Lines().Should().Equal(("Inner", 46), ("CallsTwice", 28), ("Test", 14));

		// A call that ends the scope of a local
		await debugProtocolHost.WithContinueRequest().WaitForStoppedEvent();
		Lines().Should().Equal(("Inner", 46), ("CallsInScope", 38), ("Test", 15));
		var caller = Frames()[1];
		debugProtocolHost.WithScopesRequest(caller.Id, out var scopes).WithVariablesRequest(scopes.Scopes.First().VariablesReference, out var variables);
		variables.Select(variable => variable.Name).Should().Contain("scoped");
		var scoped = variables.Single(variable => variable.Name == "scoped").Value;
		int.Parse(scoped).Should().BeGreaterThan(100);
		debugProtocolHost.SendRequestSync(new EvaluateArguments { Expression = "scoped", FrameId = caller.Id }).Result.Should().Be(scoped);

		List<StackFrame> Frames()
		{
			debugProtocolHost.WithStackTraceRequest(threadId, out var stackTrace, null);
			return stackTrace.StackFrames.Where(frame => frame.Source?.Path == filePath).ToList();
		}
		IEnumerable<(string, int)> Lines() => Frames().Select(frame => (frame.Name.Split('(')[0].Split('.')[^1], frame.Line));
	}

	// Below the runtime's exception dispatch a fault is at an exact place, the start of a statement here, and a throw in its own statement
	[Fact]
	public async Task StackTraceRequest_AtAnException_InOptimizedCode_ShowsTheStatementThatFailed()
	{
		var startSuspended = true;
		var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended, DebuggableProcessHelper.RuntimeAsyncConsoleApp);
		using var _ = adapter;
		using var __ = new ProcessKiller(p2);
		using var ___ = debugProtocolHost;

		var filePath = Path.JoinFromGitRoot("tests", "RuntimeAsyncOptimizedLib", "OptimizedCallsClass.cs");
		await debugProtocolHost
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id, justMyCode: false)
			.WaitForInitializedEvent();
		debugProtocolHost.SendRequestSync(new SetExceptionBreakpointsArguments { Filters = [], FilterOptions = [new() { FilterId = "all" }] });
		debugProtocolHost
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);

		(await LinesAtNextException()).Should().Equal(("Faults", 56), ("Test", 16));
		(await LinesAtNextException(resume: true)).Should().Equal(("Throws", 64), ("Test", 18));

		async Task<List<(string, int)>> LinesAtNextException(bool resume = false)
		{
			if (resume) debugProtocolHost.WithContinueRequest();
			var stop = await debugProtocolHost.WaitForStoppedEvent();
			stop.Reason.Should().Be(StoppedEvent.ReasonValue.Exception);
			debugProtocolHost.WithStackTraceRequest(stop.ThreadId!.Value, out var stackTrace, null);
			return stackTrace.StackFrames.Where(frame => frame.Source?.Path == filePath).Select(frame => (frame.Name.Split('(')[0].Split('.')[^1], frame.Line)).ToList();
		}
	}
}
