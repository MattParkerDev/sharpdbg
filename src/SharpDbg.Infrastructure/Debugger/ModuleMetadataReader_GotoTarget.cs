using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ModuleMetadataReader
{
	// Built on the first lookup, as decoding every method's sequence points per request is slow for a large module
	private Dictionary<DocumentHandle, List<(int MethodToken, SequencePoint SequencePoint)>>? _sequencePointsByDocument;

	/// The sequence point starting on the line that covers the column, the innermost if several do, else the first after the column.
	/// Without a column, the line's first sequence point. Null when the line has no code at or after the column
	public ResolvedBreakpoint? FindGotoTarget(SourceDocumentMatch document, int line, int? column)
	{
		var reader = _pdbMetadataReader;
		if (reader is null) return null;
		if (GetSequencePointsByDocument(reader).TryGetValue(document.Handle, out var sequencePoints) is false) return null;

		ResolvedBreakpoint? covering = null;
		ResolvedBreakpoint? after = null;
		foreach (var (token, sp) in sequencePoints)
		{
			if (sp.StartLine != line) continue;
			var target = new ResolvedBreakpoint(token, sp.Offset, sp.StartLine, sp.EndLine, sp.StartColumn, sp.EndColumn, reader.GetString(reader.GetDocument(document.Handle).Name));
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
		var reader = _pdbMetadataReader;
		if (reader is null) return [];
		if (GetSequencePointsByDocument(reader).TryGetValue(document.Handle, out var sequencePoints) is false) return [];
		return sequencePoints
			.Select(entry => entry.SequencePoint)
			.Where(sp => (sp.StartLine, sp.StartColumn).CompareTo((line, column)) >= 0 && (sp.StartLine, sp.StartColumn).CompareTo((endLine, endColumn)) <= 0)
			.Select(sp => (sp.StartLine, sp.StartColumn, sp.EndLine, sp.EndColumn));
	}

	private Dictionary<DocumentHandle, List<(int MethodToken, SequencePoint SequencePoint)>> GetSequencePointsByDocument(MetadataReader reader)
	{
		if (_sequencePointsByDocument is { } cached) return cached;
		var index = new Dictionary<DocumentHandle, List<(int MethodToken, SequencePoint SequencePoint)>>();
		foreach (var handle in reader.MethodDebugInformation)
		{
			var info = reader.GetMethodDebugInformation(handle);
			if (info.SequencePointsBlob.IsNil) continue;
			var token = MetadataTokens.GetToken(handle.ToDefinitionHandle());
			foreach (var sp in info.GetSequencePoints())
			{
				if (sp.IsHidden) continue;
				var document = sp.Document.IsNil ? info.Document : sp.Document;
				if (index.TryGetValue(document, out var list) is false) index[document] = list = [];
				list.Add((token, sp));
			}
		}
		return _sequencePointsByDocument = index;
	}
}
