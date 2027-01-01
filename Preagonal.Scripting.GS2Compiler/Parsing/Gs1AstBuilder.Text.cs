using System;
using System.Globalization;
using Antlr4.Runtime.Tree;
using Preagonal.Scripting.GSAst;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal sealed partial class Gs1AstBuilder
{
	private Expr BuildCompoundString(GS1Parser.Compound_stringContext context) => BuildText(context);

	private Expr BuildText(IParseTree context)
	{
		if (context is GS1Parser.MessageCodeContext message) return BuildMessageCode(message);
		if (context is ITerminalNode token) return new StringExpr(token.GetText().Replace("\r", "").Replace("\n", ""));
		Expr result = new StringExpr("");
		for (var i = 0; i < context.ChildCount; i++)
		{
			var next = BuildText(context.GetChild(i));
			if (context.GetChild(i) is GS1Parser.MessageCodeContext && next is StringExpr literal && literal.Value.StartsWith('#'))
			{
				// Literal message codes keep the native hash/text boundary after interpolation.
				result = AppendText(result, new StringExpr("#"));
				var tail = literal.Value[1..];
				if (i + 1 < context.ChildCount && context.GetChild(i + 1) is ITerminalNode { Symbol.Type: GS1Parser.STRING } following)
				{
					tail += following.GetText().Replace("\r", "").Replace("\n", "");
					++i;
				}

				next = new StringExpr(tail);
			}

			if (result is not StringExpr && next is StringExpr text)
			{
				// Native interpolation retains each literal brace as a separate operand.
				var start = 0;
				for (var position = 0; position < text.Value.Length; ++position)
				{
					if (text.Value[position] is not ('{' or '}')) continue;
					result = AppendText(result, new StringExpr(text.Value[start..position]));
					result = AppendText(result, new StringExpr(text.Value[position].ToString()));
					start  = position + 1;
				}

				next = new StringExpr(text.Value[start..]);
			}

			result = AppendText(result, next);
		}

		return result;
	}

	private static Expr AppendText(Expr left, Expr right) =>
		(left, right) switch
		{
			(_, StringExpr { Value.Length: 0 }) => left,
			(StringExpr { Value.Length: 0 }, _) => right,
			(StringExpr a, StringExpr b)        => new StringExpr(a.Value + b.Value),
			_                                   => new BinaryExpr(left, "@", right),
		};

	private Expr BuildMessageCode(GS1Parser.MessageCodeContext context)
	{
		var  code      = context.MESSAGECODE().GetText();
		var  arguments = context.expression();
		Expr player    = arguments.Length == 1 ? new ArrayIndexExpr(new IdentifierExpr("players"), BuildExpression(arguments[0])) : new IdentifierExpr("player");
		if (PlayerProperty(code) is { } property) return new MemberExpr(player, property);
		if (code.StartsWith("#P", StringComparison.Ordinal) || code.StartsWith("#C", StringComparison.Ordinal)) return (Expr?)BuildIndexedProperty(code, arguments, player) ?? new StringExpr(context.GetText());
		return BuildNamedCode(code, arguments, player) ?? BuildTextCode(code, arguments) ?? new StringExpr(context.GetText());
	}

	private static string? PlayerProperty(string code) =>
		code switch
		{
			"#a" => "account",
			"#n" => "nick",
			"#c" => "chat",
			"#g" => "guild",
			"#m" => "ani",
			"#1" => "swordimg",
			"#2" => "shieldimg",
			"#3" => "headimg",
			"#5" => "horseimg",
			"#6" => "carrynpc",
			"#8" => "bodyimg",
			_    => null,
		};

	private ArrayIndexExpr? BuildIndexedProperty(string code, GS1Parser.ExpressionContext[] arguments, Expr player)
	{
		var index = int.TryParse(code.AsSpan(2), out var value) ? new NumberExpr(value.ToString(CultureInfo.InvariantCulture)) : arguments.Length == 1 ? BuildExpression(arguments[0]) : null;
		if (index == null) return null;
		return new(new MemberExpr(code.Length > 2 ? player : new IdentifierExpr("player"), code[1] == 'P' ? "attr" : "colors"), index);
	}

	private Expr? BuildNamedCode(string code, GS1Parser.ExpressionContext[] arguments, Expr player) =>
		(code, arguments.Length) switch
		{
			("#f", _)         => new IdentifierExpr("image") { IsGs1Embedded = true },
			("#D", 0)         => new IdentifierExpr("downloadfile"),
			("#N", 0)         => new IdentifierExpr("name"),
			("#N", 1)         => new MemberExpr(new ArrayIndexExpr(new IdentifierExpr("npcs"), BuildExpression(arguments[0])), "name"),
			("#F", 0)         => new MemberExpr(new IdentifierExpr("level"), "name"),
			("#L", _)         => new MemberExpr(new MemberExpr(player, "level"), "name"),
			("#w" or "#W", 1) => new MemberExpr(new ArrayIndexExpr(new MemberExpr(new IdentifierExpr("player"), "weapons"), BuildExpression(arguments[0])), code == "#W" ? "image" : "name"),
			("#w" or "#W", _) => new MemberExpr(new MemberExpr(new IdentifierExpr("player"), "weapon"), code == "#W" ? "image" : "name"),
			_                 => null,
		};

	private Expr? BuildTextCode(string code, GS1Parser.ExpressionContext[] arguments) =>
		(code, arguments.Length) switch
		{
			("#s", 1) => new DynamicVarExpr(BuildText(arguments[0])),
			("#v", 1) => new CastExpr("float", BuildExpression(arguments[0])),
			("#p", 1) => new ArrayIndexExpr(new IdentifierExpr("params"), BuildExpression(arguments[0])),
			("#t", 1) => new ArrayIndexExpr(new IdentifierExpr("tokens"), BuildExpression(arguments[0])),
			("#I", 2) => new ArrayIndexExpr(new DynamicVarExpr(BuildText(arguments[0])), BuildExpression(arguments[1])),
			("#e", 3) => new MethodCallExpr(BuildExpression(arguments[2]), "substring", [BuildExpression(arguments[0]), BuildExpression(arguments[1])]) { IsGs1Embedded = true },
			("#T", 1) => new MethodCallExpr(TrimArgument(BuildExpression(arguments[0])), "trim", []) { IsGs1Embedded                                                    = true },
			_         => null,
		};
}