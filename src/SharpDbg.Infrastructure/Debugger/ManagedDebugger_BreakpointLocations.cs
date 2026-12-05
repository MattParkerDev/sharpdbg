namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	/// <summary>
	/// The source positions a breakpoint can bind to that start in the range, sorted. Without an end, the range is the rest of
	/// the line. None when no loaded module has symbols for the document. Lines and columns are 1 based
	/// </summary>
	public List<(int Line, int Column, int EndLine, int EndColumn)> GetBreakpointLocations(string filePath, int line, int? column, int? endLine, int? endColumn)
	{
		return FindBestDocumentMatches(filePath)
			.SelectMany(match => match.Module.MetadataReader.FindBreakpointLocations(match.Document, line, column ?? 1, endLine ?? line, endColumn ?? int.MaxValue))
			.Distinct()
			.Order()
			.ToList();
	}
}
