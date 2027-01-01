using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ModuleMetadataReader
{
	// Built on the first lookup, as decoding every method's sequence points per request is slow for a large module
	private Dictionary<DocumentHandle, List<(int MethodToken, SourceSequencePoint SequencePoint)>>? _sequencePointsByDocument;

	/// The sequence point starting on the line that covers the column, the innermost if several do, else the first after the column.
	/// Without a column, the line's first sequence point. Null when the line has no code at or after the column
	public ResolvedBreakpoint? FindGotoTarget(SourceDocumentMatch document, int line, int? column)
	{
		if (GetSequencePointsByDocument().TryGetValue(document.Handle, out var sequencePoints) is false) return null;
		var documentName = GetDocumentName(document.Handle);

		ResolvedBreakpoint? covering = null;
		ResolvedBreakpoint? after = null;
		foreach (var (token, sp) in sequencePoints)
		{
			if (sp.StartLine != line) continue;
			var target = new ResolvedBreakpoint(token, sp.Offset, sp.StartLine, sp.EndLine, sp.StartColumn, sp.EndColumn, documentName);
			// The end column is exclusive
			var endsAfterColumn = column is null || sp.EndLine > line || sp.EndColumn > column;
			if (column is not null && sp.StartColumn <= column && endsAfterColumn)
			{
				if (covering is null || sp.StartColumn > covering.StartColumn) covering = target;
			}
			else if (endsAfterColumn && (after is null || sp.StartColumn < after.StartColumn))
			{
				after = target;
			}
		}
		return covering ?? after;
	}

	/// The sequence points starting in the range, both ends inclusive. Only the start counts, as clients draw a location at its
	/// start, so one starting on an earlier line would be drawn outside the range asked about
	public IEnumerable<(int StartLine, int StartColumn, int EndLine, int EndColumn)> FindBreakpointLocations(SourceDocumentMatch document, int line, int column, int endLine, int endColumn)
	{
		if (GetSequencePointsByDocument().TryGetValue(document.Handle, out var sequencePoints) is false) return [];
		return sequencePoints
			.Select(entry => entry.SequencePoint)
			.Where(sp => (sp.StartLine, sp.StartColumn).CompareTo((line, column)) >= 0 && (sp.StartLine, sp.StartColumn).CompareTo((endLine, endColumn)) <= 0)
			.Select(sp => (sp.StartLine, sp.StartColumn, sp.EndLine, sp.EndColumn));
	}

	// The newest version of each method, as a breakpoint binds to the code that new calls run
	private Dictionary<DocumentHandle, List<(int MethodToken, SourceSequencePoint SequencePoint)>> GetSequencePointsByDocument()
	{
		if (_sequencePointsByDocument is { } cached) return cached;
		var index = new Dictionary<DocumentHandle, List<(int MethodToken, SourceSequencePoint SequencePoint)>>();
		foreach (var token in GetMethodsWithDebugInformation())
		{
			foreach (var sp in GetSequencePoints(token))
			{
				if (sp.IsHidden) continue;
				if (index.TryGetValue(sp.Document, out var list) is false) index[sp.Document] = list = [];
				list.Add((token, sp));
			}
		}
		return _sequencePointsByDocument = index;
	}
}
