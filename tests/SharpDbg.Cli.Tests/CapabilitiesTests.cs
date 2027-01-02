using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;

namespace SharpDbg.Cli.Tests;

public class CapabilitiesTests(ITestOutputHelper testOutputHelper)
{
	// The exception filters take conditions (ExceptionTests.ExceptionFilters_*Condition*): a client offers Edit Condition... only when told
	[Fact]
	public void Initialize_ExceptionFiltersAnnounceConditions()
	{
		var (host, adapter) = TestHelper.GetLaunchDebugProtocolHostInProc(testOutputHelper);
		using var _ = adapter;
		using var __ = host;

		var capabilities = host.SendRequestSync(DebugAdapterProcessHelper.GetInitializeRequest());

		capabilities.ExceptionBreakpointFilters.Should().NotBeNullOrEmpty();
		capabilities.ExceptionBreakpointFilters!.Should().AllSatisfy(filter =>
		{
			filter.SupportsCondition.Should().BeTrue($"the filter '{filter.Filter}' takes a condition");
			filter.ConditionDescription.Should().NotBeNullOrWhiteSpace();
		});
	}
}
