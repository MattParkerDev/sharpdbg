namespace SharpDbg.Infrastructure.Debugger.Breakpoints;

/// <summary>
/// Which hits of a breakpoint count, by hit count. Parsed from e.g. "5", "==5", ">=10", "&lt;3", "%2"
/// </summary>
public closed record HitCondition
{
	public sealed record EqualTo(int Count) : HitCondition;
	public sealed record GreaterThan(int Count) : HitCondition;
	public sealed record AtLeast(int Count) : HitCondition;
	public sealed record LessThan(int Count) : HitCondition;
	public sealed record AtMost(int Count) : HitCondition;
	public sealed record EveryNth(int Interval) : HitCondition;

	/// <summary>Could not be parsed, so no hit ever matches</summary>
	public sealed record Invalid(string Text) : HitCondition;

	/// <returns>null when there is no hit condition</returns>
	public static HitCondition? Parse(string? text)
	{
		if (string.IsNullOrWhiteSpace(text)) return null;
		var span = text.AsSpan().Trim();
		return span switch
		{
			['>', '=', ..] => Number(span[2..], count => new AtLeast(count)),
			['>', ..] => Number(span[1..], count => new GreaterThan(count)),
			['<', '=', ..] => Number(span[2..], count => new AtMost(count)),
			['<', ..] => Number(span[1..], count => new LessThan(count)),
			['%', ..] => int.TryParse(span[1..], out var interval) && interval > 0 ? new EveryNth(interval) : new Invalid(text),
			['=', '=', ..] => Number(span[2..], count => new EqualTo(count)),
			_ => Number(span, count => new EqualTo(count))
		};

		HitCondition Number(ReadOnlySpan<char> number, Func<int, HitCondition> create) => int.TryParse(number, out var count) ? create(count) : new Invalid(text);
	}

	public bool Matches(int hitCount) => this switch
	{
		EqualTo equalTo => hitCount == equalTo.Count,
		GreaterThan greaterThan => hitCount > greaterThan.Count,
		AtLeast atLeast => hitCount >= atLeast.Count,
		LessThan lessThan => hitCount < lessThan.Count,
		AtMost atMost => hitCount <= atMost.Count,
		EveryNth everyNth => hitCount % everyNth.Interval == 0,
		Invalid => false
	};
}
