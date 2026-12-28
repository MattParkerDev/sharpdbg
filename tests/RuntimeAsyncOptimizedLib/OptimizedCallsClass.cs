using System.Runtime.CompilerServices;

namespace RuntimeAsyncOptimizedLib;

// Built optimized: nothing follows a call in its statement, so the address it returns to is the start of the next one. StackTraceTests relies
// on the line numbers
public static class OptimizedCallsClass
{
	private static int _count;

	[MethodImpl(MethodImplOptions.NoInlining)]
	public static void Test()
	{
		CallsTwice();
		CallsInScope();
		try { Faults(null!); }
		catch (NullReferenceException) { }
		try { Throws(1); }
		catch (InvalidOperationException) { }
		GC.KeepAlive(_count);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void CallsTwice()
	{
		Inner();
		_count += 2;
		Inner();
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void CallsInScope()
	{
		if (_count is not 0)
		{
			var scoped = _count + 100;
			Keep(ref scoped);
			Inner();
		}
		_count++;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void Inner()
	{
		_count++;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void Keep(ref int value) => value++;

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void Faults(Holder holder)
	{
		_count++;
		holder.Value = 1;
		_count++;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void Throws(int value)
	{
		if (value is not 0)
			throw new InvalidOperationException();
		_count++;
	}

	private sealed class Holder
	{
		public int Value;
	}
}
