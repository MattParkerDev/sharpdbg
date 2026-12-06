using System.Text;
using ICorDebugSharp;
using SharpDbg.Infrastructure.Debugger.Breakpoints;
using SharpDbg.Infrastructure.Debugger.ExpressionEvaluator;

namespace SharpDbg.Infrastructure.Debugger;

public partial class ManagedDebugger
{
	// Matched case-sensitively, as a prefix of what follows the '$' (so '$HITCOUNTX' is the hit count then 'X').
	// Anything else after a '$' is literal text
	private static readonly string[] LogpointTokens = ["$FUNCTION", "$CALLER", "$TID", "$TNAME", "$PID", "$PNAME", "$FILEPOS", "$HITCOUNT"];

	private string? _debuggeeProcessPath;

	private async Task LogLogpointMessage(ICorDebugThread corThread, BreakpointInfo breakpoint, string logMessage)
	{
		string message;
		try
		{
			message = await FormatLogpointMessage(corThread, breakpoint, logMessage);
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Failed to format logpoint message '{logMessage}': {ex}");
			message = logMessage;
		}
		OnLogpointOutput?.Invoke(message + "\n");
	}

	/// <summary>Formats a logpoint's message: '{expression}' is replaced by the expression's value as the watch window shows it,
	/// or '&lt;Failed to evaluate 'expression': 'error'&gt;', and the $ tokens outside expressions by their values</summary>
	private async Task<string> FormatLogpointMessage(ICorDebugThread corThread, BreakpointInfo breakpoint, string logMessage)
	{
		var threadId = new ThreadId(corThread.Id);
		var topFrame = new FrameStackDepth(0);
		var builder = new StringBuilder();
		// The same syntax as DebuggerDisplay: nested braces and string literals are skipped when finding the end of an expression,
		// ',nq' drops a string's quotes, and an unterminated '{' is literal text
		foreach (var segment in ParseDebuggerDisplay(logMessage))
		{
			if (segment.Expression is null)
			{
				AppendWithLogpointTokens(builder, logMessage.AsSpan(segment.Literal), corThread, breakpoint);
				continue;
			}
			builder.Append(await EvaluateLogpointExpression(segment.Expression, segment.NoQuotes, corThread, threadId, topFrame));
		}
		return builder.ToString();
	}

	private async Task<string> EvaluateLogpointExpression(string expression, bool noQuotes, ICorDebugThread corThread, ThreadId threadId, FrameStackDepth frameStackDepth)
	{
		try
		{
			var evalContext = new CompiledExpressionEvaluationContext(corThread, threadId, frameStackDepth);
			using var result = await _expressionEvaluator.Evaluate(expression, evalContext);
			if (result.Error is not null) return FailedToEvaluate(result.Error);
			var formatted = await FormatCorDebugValueAsync(ResolveCorDebugValue(result.Value!), threadId, frameStackDepth, escapeStringValue: noQuotes is false);
			return formatted.Value;
		}
		catch (Exception ex)
		{
			return FailedToEvaluate(ex.Message);
		}

		string FailedToEvaluate(string error) => $"<Failed to evaluate '{expression}': '{error}'>";
	}

	private void AppendWithLogpointTokens(StringBuilder builder, ReadOnlySpan<char> text, ICorDebugThread corThread, BreakpointInfo breakpoint)
	{
		while (text.IndexOf('$') is var index and >= 0)
		{
			builder.Append(text[..index]);
			text = text[index..];
			string? token = null;
			foreach (var candidate in LogpointTokens)
			{
				if (text.StartsWith(candidate, StringComparison.Ordinal)) token = candidate;
			}
			if (token is null)
			{
				builder.Append('$');
				text = text[1..];
				continue;
			}
			builder.Append(GetLogpointTokenValue(token, corThread, breakpoint));
			text = text[token.Length..];
		}
		builder.Append(text);
	}

	private string GetLogpointTokenValue(string token, ICorDebugThread corThread, BreakpointInfo breakpoint)
	{
		try
		{
			return token switch
			{
				"$FUNCTION" => GetLogpointMethodName(EnumerateFramesForThread(corThread).OfType<ICorDebugILFrame>().FirstOrDefault(), MethodNameStyle.Qualified),
				"$CALLER" => GetLogpointMethodName(EnumerateFramesForThread(corThread).OfType<ICorDebugILFrame>().Skip(1).FirstOrDefault(), MethodNameStyle.Signature),
				"$TID" => corThread.Id.ToString(),
				"$TNAME" => corThread.GetThreadNameOrNull() ?? "<No Thread Name>",
				"$PID" => CorProcess!.Id.ToString(),
				"$PNAME" => _debuggeeProcessPath ??= GetDebuggeeProcessPath(),
				"$FILEPOS" => breakpoint switch
				{
					SourceBreakpoint source => $"{source.FilePath}:{source.Line}",
					FunctionBreakpoint function => function.FunctionName
				},
				"$HITCOUNT" => breakpoint.HitCount.ToString(),
				_ => token
			};
		}
		catch (Exception ex)
		{
			_logger?.Invoke($"Failed to get the value of logpoint token {token}: {ex.Message}");
			return token;
		}
	}

	private string GetLogpointMethodName(ICorDebugILFrame? frame, MethodNameStyle style)
	{
		if (frame is null) return "<Unknown>";
		var function = frame.Function;
		var module = _modules[function.Module.BaseAddress];
		var kickoffMethodToken = module.MetadataReader.GetStateMachineKickoffMethodToken(function.Token);
		return GetMethodFormattedName(module, kickoffMethodToken ?? function.Token, frame.TypeParameters, style);
	}

	private string GetDebuggeeProcessPath()
	{
		using var process = System.Diagnostics.Process.GetProcessById(CorProcess!.Id);
		return process.MainModule?.FileName ?? "<Unknown>";
	}
}
