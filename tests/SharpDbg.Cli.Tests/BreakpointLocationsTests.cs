using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class BreakpointLocationsTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string GotoFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "GotoClass.cs");
	private static readonly string ColumnFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "ColumnBreakpointClass.cs");
	private static readonly string LambdaFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "Lambdas", "MyLambdaClass.cs");

	[Fact]
	public async Task BreakpointLocations_ReturnTheSequencePointsStartingInTheRange()
	{
		var (host, disposable) = await StopInGotoClass();
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		// The three statements of the for loop's header
		Locations(host, GotoFile, 12).Should().Equal((12, 8, 12, 17), (12, 19, 12, 24), (12, 26, 12, 29));
		// Both ends of the range are inclusive
		Locations(host, GotoFile, 12, column: 19).Should().Equal((12, 19, 12, 24), (12, 26, 12, 29));
		Locations(host, GotoFile, 12, column: 20).Should().Equal((12, 26, 12, 29));
		Locations(host, GotoFile, 12, column: 1, endLine: 12, endColumn: 19).Should().Equal((12, 8, 12, 17), (12, 19, 12, 24));
		Locations(host, GotoFile, 7, column: 5, endLine: 9, endColumn: 3).Should().Equal((8, 3, 8, 16), (9, 3, 9, 17));
		Locations(host, GotoFile, 5, endLine: 7).Should().Equal((6, 2, 6, 3), (7, 3, 7, 19));

		// A statement spanning several lines is found only from the line it starts on
		Locations(host, ColumnFile, 12).Should().Equal((12, 3, 14, 11));
		Locations(host, ColumnFile, 13).Should().BeEmpty();
		Locations(host, ColumnFile, 14).Should().Equal((14, 12, 14, 34));
		// A lambda's body is in another method
		Locations(host, LambdaFile, 57).Should().Equal((57, 3, 57, 30), (57, 17, 57, 29));
	}

	[Fact]
	public async Task BreakpointLocations_NoCodeOrUnknownDocument_ReturnsNone()
	{
		var (host, disposable) = await StopInGotoClass();
		using var _ = disposable;
		using var assertionScope = new AssertionScope();

		Locations(host, GotoFile, 10).Should().BeEmpty("line 10 is blank");
		Locations(host, GotoFile, 5).Should().BeEmpty("line 5 is the method's signature");
		Locations(host, GotoFile, 9, endLine: 7).Should().BeEmpty("the range ends before it starts");
		Locations(host, Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "DoesNotExist.cs"), 3).Should().BeEmpty("no module has symbols for it");
	}

	private async Task<(DebugProtocolHost, IDisposable)> StopInGotoClass()
	{
		var startSuspended = true;
		var (host, adapter, p2) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended);
		var disposable = new CompositeDisposable(host, new ProcessKiller(p2), adapter);

		await host
			.WithInitializeRequest()
			.WithAttachRequest(p2.Id)
			.WaitForInitializedEvent();
		host
			.WithBreakpointsRequest([8], GotoFile)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(p2.Id, startSuspended);
		(await host.WaitForStoppedEvent()).ReadStopInfo().Should().Be((GotoFile, 8, 3));
		return (host, disposable);
	}

	private static DapResult<BreakpointLocationsResponse> Request(DebugProtocolHost host, string file, int line, int? column = null, int? endLine = null, int? endColumn = null) =>
		host.SendRequest(new BreakpointLocationsArguments { Source = new Source { Path = file }, Line = line, Column = column, EndLine = endLine, EndColumn = endColumn });

	private static List<(int, int?, int?, int?)> Locations(DebugProtocolHost host, string file, int line, int? column = null, int? endLine = null, int? endColumn = null) =>
		Request(host, file, line, column, endLine, endColumn) switch
		{
			BreakpointLocationsResponse response => response.Breakpoints.Select(b => (b.Line, b.Column, b.EndLine, b.EndColumn)).ToList(),
			DapError error => throw new AssertionFailedException($"Expected a response, but got error '{error.Message}'"),
			_ => throw new AssertionFailedException("Expected a response, but got nothing")
		};

	private sealed class CompositeDisposable(params IDisposable[] disposables) : IDisposable
	{
		public void Dispose()
		{
			foreach (var disposable in disposables) disposable.Dispose();
		}
	}
}
