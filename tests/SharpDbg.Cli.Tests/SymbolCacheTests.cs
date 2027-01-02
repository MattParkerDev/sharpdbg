using AwesomeAssertions;
using SharpDbg.Cli.Tests.Helpers;

namespace SharpDbg.Cli.Tests;

public class SymbolCacheTests(ITestOutputHelper testOutputHelper)
{
	// A fresh home has no ~/.local/share: the decompiled symbols must still go there, not into Temp/ under the current directory
	[Fact]
	public async Task StepIntoModuleWithoutSymbols_HomeWithoutLocalShare_CachesUnderHomeNotTheWorkingDirectory()
	{
		Assert.SkipWhen(OperatingSystem.IsWindows(), "LocalApplicationData does not come from HOME on Windows");
		var home = Directory.CreateTempSubdirectory("sharpdbg-home-");
		var workingDirectory = Directory.CreateTempSubdirectory("sharpdbg-cwd-");
		try
		{
			var startSuspended = true;
			var (debugProtocolHost, adapter, p2) = TestHelper.GetRunningDebugProtocolHostOop(testOutputHelper, startSuspended, configureAdapter: startInfo =>
			{
				startInfo.Environment["HOME"] = home.FullName;
				startInfo.Environment.Remove("XDG_DATA_HOME");
				startInfo.WorkingDirectory = workingDirectory.FullName;
			});
			using (adapter)
			using (new ProcessKiller(p2))
			using (debugProtocolHost)
			{
				await debugProtocolHost
					.WithInitializeRequest()
					.WithAttachRequest(p2.Id, false)
					.WaitForInitializedEvent();
				debugProtocolHost
					.WithBreakpointsRequest(15)
					.WithConfigurationDoneRequest()
					.WithOptionalResumeRuntime(p2.Id, startSuspended);

				var stoppedEvent = await debugProtocolHost.WaitForStoppedEvent();
				var stoppedEvent2 = await debugProtocolHost.WithStepInRequest(stoppedEvent.ThreadId!.Value).WaitForStoppedEvent();
				stoppedEvent2.ReadStopInfo().filePath.Should().EndWith("Console.cs");
			}

			Directory.Exists(Path.Combine(workingDirectory.FullName, "Temp")).Should().BeFalse();
			Directory.Exists(Path.Combine(home.FullName, ".local", "share", "Temp", "SharpIdeSymbolCache", "System.Console")).Should().BeTrue();
		}
		finally
		{
			home.Delete(recursive: true);
			workingDirectory.Delete(recursive: true);
		}
	}
}
