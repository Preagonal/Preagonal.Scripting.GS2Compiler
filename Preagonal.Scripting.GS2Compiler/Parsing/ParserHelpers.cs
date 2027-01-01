using System;
using System.Linq;
using Antlr4.Runtime;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal static class ParserHelpers
{
	public static string NormalizeOperator(string op) =>
		op switch
		{
			":=" => "=",
			"<>" => "!=",
			_    => op,
		};

	public static (string Name, string? ObjectName) SplitFunctionName(string text)
	{
		var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
		return parts.Length <= 1 ? (text, null) : (parts[^1], string.Join('.', parts.Take(parts.Length - 1)));
	}

	public static ParseFailure Failure(ParserRuleContext context) => new(context.Start.Line);
}