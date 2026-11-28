namespace DebuggableConsoleApp;

// The worker hits a breakpoint over and over so that, while the test thread is stepped, some of its hits come in the same stop as a
// step finishing
public static class OtherThreadBreakpointDuringStepClass
{
	private static int _workerHits;
	private static volatile bool _stopWorker;

	public static void Test()
	{
		_stopWorker = false;
		_workerHits = 0;
		// The test thread only goes on once the worker is running RunWorker, so the worker is always there when the test stops
		using var workerStarted = new Barrier(2);
		var worker = new Thread(() => RunWorker(workerStarted)) { IsBackground = true, Name = "OtherThreadBreakpointDuringStepWorker" };
		worker.Start();
		workerStarted.SignalAndWait();
		var steps = 0;
		for (var i = 0; i < 1000; i++)
		{
			steps++;
			steps++;
		}
		_stopWorker = true;
		worker.Join();
	}

	private static void RunWorker(Barrier started)
	{
		started.SignalAndWait();
		while (_stopWorker is false)
		{
			// The test reads the local: evaluating the static field takes func-evals, which let the stepping thread run
			var hit = _workerHits;
			_workerHits = hit + 1;
			for (var spin = 0; spin < 200000; spin++) { }
		}
	}
}
