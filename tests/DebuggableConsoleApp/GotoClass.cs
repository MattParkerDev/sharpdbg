namespace DebuggableConsoleApp;

public static class GotoClass
{
	public static void Test()
	{
		var counter = 0;
		counter += 1;
		counter += 10;

		counter += 100;
		for (var i = 0; i < 2; i++)
		{
			counter += 1000;
		}
		counter = Helper(counter);
	}

	private static int Helper(int value)
	{
		return value + 1;
	}
}
