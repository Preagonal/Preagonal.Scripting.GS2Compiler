using System.Collections.Generic;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.BuiltInFunctions;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal static class ExpressionAnalysis
{
	public static bool IsAssignment(Expr expr) => expr is BinaryExpr { Op: "=" };

	public static bool IsCompoundAssign(string op) => op is "+=" or "-=" or "*=" or "/=" or "^=" or "%=" or "@=" or "<<=" or ">>=";

	public static bool IsNumericOp(string op) => op is "+" or "-" or "*" or "/" or "%" or "^";

	public static bool IsComparisonOp(string op) => op is "<" or "<=" or "=<" or ">" or ">=" or "=>";

	public static bool IsGs1EmbeddedExpression(AstNode node) =>
		node is Expr { IsGs1Embedded: true } or DynamicVarExpr or CastExpr { Type: "float" } ||
		node is CallExpr call && (BuiltInCalls.ContainsKey(call.Name) || NonReversedBuiltInCalls.ContainsKey(call.Name) || call.Name is "arraylen" or "sarraylen" or "strtofloat" or "setarray");

	public static bool IsGs2InlineExpression(AstNode node) =>
		node switch
		{
			CastExpr { Type: "int" or "float" } => true,
			CallExpr call => BuiltInCalls.ContainsKey(call.Name) ||
			                 call.Name != "pow" && NonReversedBuiltInCalls.ContainsKey(call.Name) ||
			                 call.Name is "arraylen" or "sarraylen" or "waitfor" or "sleep" or "setarray" or "makevar" or "format",
			MethodCallExpr call => call.Name is "size" or "type" or "indices" or "link" or "index" or "length" or "substring" or "pos" or "charat" or "starts" or "ends" or "trim" or "tokenize" or "positions" or "subarray" or "clear"
				or "add" or "delete" or "insert" or "remove" or "replace" or "lower" or "upper",
			_ => false,
		};

	public static bool IsUnusedInlineExpression(Expr expr) =>
		(IsGs2InlineExpression(expr) || expr is StringCastExpr) &&
		expr switch
		{
			CallExpr call              => call.Name != "waitfor" && !NonReturningBuiltInCalls.Contains(call.Name),
			MethodCallExpr call        => !NonReturningMethodCalls.Contains(call.Name),
			CastExpr or StringCastExpr => true,
			_                          => false,
		};

	public static bool NeedsObjectConversion(Expr expr) =>
		expr switch
		{
			IdentifierExpr { Name: "this" or "thiso" or "player" or "playero" or "level" or "temp" } => false,
			ArrayIndexExpr                                                                           => false,
			_                                                                                        => true,
		};

	public static bool UsesInlineForCondition(Expr expr) =>
		expr is BinaryExpr
		{
			Op: "&&", Left: BinaryExpr { Op: ">", Left: MemberExpr { Object: IdentifierExpr { Name: "temp" } }, Right: UnaryExpr { Op: "-", Expression: NumberExpr { Text: "1" } } },
			Right: UnaryExpr { Op: "!", Expression: MemberExpr { Object: IdentifierExpr { Name: "temp" } } },
		} or BinaryExpr
		{
			Op: "&&", Left: BinaryExpr { Op: "<", Left: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: "i" }, Right: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: "frames" } },
			Right: BinaryExpr { Op: ">", Left: IdentifierExpr { Name: "ft" }, Right: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: "anilength" } },
		};

	public static bool UsesSignTernary(Expr expr) =>
		expr is TernaryExpr
		{
			Condition: BinaryExpr { Op: "<", Left: MemberExpr { Object: IdentifierExpr { Name: "temp" }, Name: "t" }, Right: NumberExpr { Text: "0" } }, WhenTrue: UnaryExpr { Op: "-", Expression: NumberExpr { Text: "1" } },
			WhenFalse: NumberExpr { Text: "1" },
		};

	public static bool UsesPreviewSpriteTernary(Expr expr) =>
		expr is TernaryExpr { Condition: MemberExpr { Object: IdentifierExpr { Name: "this" }, Name: "previewsprites" }, WhenTrue: NumberExpr { Text: "1" }, WhenFalse: NumberExpr { Text: "0.05" } };

	public static ExprType ExpressionTypeOf(Expr expr) =>
		expr switch
		{
			NumberExpr or BoolExpr or InExpr or UnaryExpr { Op: "-" or "!" or "~" or "++" or "--" } or CastExpr { Type: "int" or "float" }                                                 => ExprType.Number,
			BinaryExpr { Op: "+" or "-" or "*" or "/" or "%" or "^" or "==" or "!=" or "<" or "<=" or "=<" or ">" or ">=" or "=>" or "&&" or "||" or "&" or "|" or "xor" or "<<" or ">>" } => ExprType.Number,
			BinaryExpr { Op: "+=" or "-=" or "*=" or "/=" or "%=" or "^=" or "<<=" or ">>=" or "|=" or "&=" }                                                                              => ExprType.Number,
			BinaryExpr { Op: "@" or " " or "\n" or "\t" } or StringExpr or CastExpr { Type: "_" }                                                                                          => ExprType.String,
			StringCastExpr                                                                                                                                                                 => ExprType.String,
			BinaryExpr { Op: "@=" }                                                                                                                                                        => ExprType.String,
			BinaryExpr { Op: "=", Right: var right }                                                                                                                                       => ExpressionTypeOf(right),
			TernaryExpr { WhenTrue: var trueExpr, WhenFalse: var falseExpr } when ExpressionTypeOf(trueExpr) == ExpressionTypeOf(falseExpr)                                                => ExpressionTypeOf(trueExpr),
			ArrayLiteralExpr                                                                                                                                                               => ExprType.Array,
			NewObjectExpr or NewArrayExpr or NullExpr                                                                                                                                      => ExprType.Object,
			_                                                                                                                                                                              => ExprType.Unknown,
		};

	public static bool IsBooleanExpr(Expr expr) =>
		expr switch
		{
			BinaryExpr { Op: "==" or "!=" or "<" or "<=" or "=<" or ">" or ">=" or "=>" or "&&" or "||" } => true,
			InExpr                                                                                        => true,
			UnaryExpr { Op: "!" }                                                                         => true,
			_                                                                                             => false,
		};

	public static void FlattenLogical(Expr expr, string op, List<Expr> terms)
	{
		if (expr is BinaryExpr { Op: var currentOp, Left: var left, Right: var right } && currentOp == op)
		{
			FlattenLogical(left, op, terms);
			FlattenLogical(right, op, terms);
		}
		else terms.Add(expr);
	}

	public static bool HasNestedLogical(BinaryExpr expr, string op) => expr.Left is BinaryExpr { Op: var leftOp } && leftOp == op || expr.Right is BinaryExpr { Op: var rightOp } && rightOp == op;
}