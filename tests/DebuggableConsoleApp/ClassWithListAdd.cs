namespace DebuggableConsoleApp;

public static class ClassWithListAdd
{
	public static void Test()
	{
		var list = new List<int>();
		list.Add(1);
		var count = list.Count;
	}
}
