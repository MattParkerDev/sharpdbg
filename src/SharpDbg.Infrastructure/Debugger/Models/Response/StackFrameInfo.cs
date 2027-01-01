namespace SharpDbg.Infrastructure.Debugger.Models.Response;

public class StackFrameInfo
{
	public required int Id { get; set; }
	public required string Name { get; set; }
	public required int Line { get; set; }
	public required int? EndLine { get; set; }
	public required int Column { get; set; }
	public required int? EndColumn { get; set; }
	public required string? Source { get; set; }
	public required bool IsUserCode { get; set; }
	public required bool IsResolved { get; set; }
	public required DecompiledSourceInfo? DecompiledSourceInfo { get; set; }
	/// <summary>Set when the client cannot open <see cref="Source"/> from disk but can ask for its text</summary>
	public SourceReferenceInfo? SourceReference { get; set; }
}
