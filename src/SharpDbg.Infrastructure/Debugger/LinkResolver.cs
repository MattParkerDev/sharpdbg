namespace SharpDbg.Infrastructure.Debugger;

// 🤖
internal static class LinkResolver
{
	private const int MaxLinks = 40; // the limit Linux has, so that a cycle ends

	/// The path with every symbolic link in it followed, folders included: <see cref="FileSystemInfo.ResolveLinkTarget"/> follows only a
	/// link at the end of the path. A part that cannot be read is kept as it is
	internal static string ResolveLinks(string path)
	{
		var fullPath = Path.GetFullPath(path);
		var current = Path.GetPathRoot(fullPath)!;
		var remaining = new Stack<string>(Split(fullPath[current.Length..]).Reverse());
		var links = 0;
		while (remaining.TryPop(out var component))
		{
			var next = Path.Combine(current, component);
			if (GetLinkTarget(next) is not { } target || ++links > MaxLinks)
			{
				current = next;
				continue;
			}
			// The target is relative to the folder holding the link, and may itself go through links
			var targetPath = Path.GetFullPath(target, current);
			current = Path.GetPathRoot(targetPath)!;
			foreach (var part in Split(targetPath[current.Length..]).Reverse()) remaining.Push(part);
		}
		return current;
	}

	private static IEnumerable<string> Split(string path) =>
		path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

	private static string? GetLinkTarget(string path)
	{
		try
		{
			return new FileInfo(path).LinkTarget;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}
}
