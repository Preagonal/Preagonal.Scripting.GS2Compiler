using System;
using System.Collections.Generic;
using Preagonal.Scripting.GSAst;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal static class Gs1EventFlagScanner
{
	private static readonly Dictionary<string, int> EventFlags = new(StringComparer.OrdinalIgnoreCase)
	{
		["playerenters"]      = 1 << 0,
		["playertouchsme"]    = 1 << 1,
		["playertouchsother"] = 1 << 2,
		["playerchats"]       = 1 << 3,
		["playerhurt"]        = 1 << 4,
		["playerdies"]        = 1 << 5,
		["playerlaysitem"]    = 1 << 6,
		["playerendsreading"] = 1 << 7,
		["compusdied"]        = 1 << 8,
		["emoticon"]          = 1 << 9,
		["mousedown"]         = 1 << 10,
		["mouseup"]           = 1 << 11,
		["mousewheel"]        = 1 << 12,
		["exploded"]          = 1 << 13,
		["wasshot"]           = 1 << 14,
		["waspelt"]           = 1 << 15,
		["keypressed"]        = 1 << 16,
		["actionprojectile2"] = 1 << 17,
		["playerleaves"]      = 1 << 21,
		["washit"]            = 1 << 22,
		["shapetrigger"]      = 1 << 25,
		["playanimation"]     = 1 << 26,
		["pkzonechanges"]     = 1 << 27,
	};

	public static int Scan(Stmt statement) => ScanStatement(statement);

	private static int ScanStatements(List<Stmt> statements)
	{
		var flags                                   = 0;
		foreach (var statement in statements) flags |= ScanStatement(statement);
		return flags;
	}

	private static int ScanStatement(Stmt statement) =>
		statement switch
		{
			ExprStmt exprStmt       => ScanExpression(exprStmt.Expression),
			InlineStmt inline       => ScanStatement(inline.Statement),
			BlockStmt block         => ScanStatements(block.Body),
			ReturnStmt returnStmt   => ScanExpression(returnStmt.Expression),
			IfStmt ifStmt           => ScanExpression(ifStmt.Condition) | ScanStatements(ifStmt.ThenBody) | ScanStatements(ifStmt.ElseBody),
			ForStmt forStmt         => ScanExpression(forStmt.Init) | ScanExpression(forStmt.Condition) | ScanExpression(forStmt.Post) | ScanStatements(forStmt.Body),
			ForEachStmt forEachStmt => ScanExpression(forEachStmt.Name) | ScanExpression(forEachStmt.Source) | ScanStatements(forEachStmt.Body),
			WhileStmt whileStmt     => ScanExpression(whileStmt.Condition) | ScanStatements(whileStmt.Body),
			WithStmt withStmt       => ScanExpression(withStmt.Target) | ScanStatements(withStmt.Body),
			SwitchStmt switchStmt   => ScanSwitch(switchStmt),
			NewStmt newStmt         => ScanExpressions(newStmt.Args) | ScanStatements(newStmt.Body),
			_                       => 0,
		};

	private static int ScanSwitch(SwitchStmt statement)
	{
		var flags = ScanExpression(statement.Expression);
		foreach (var switchCase in statement.Cases)
		{
			foreach (var label in switchCase.Labels) flags |= ScanExpression(label);
			flags |= ScanStatements(switchCase.Body);
		}

		return flags;
	}

	private static int ScanExpressions(IEnumerable<Expr> expressions)
	{
		var flags                                     = 0;
		foreach (var expression in expressions) flags |= ScanExpression(expression);
		return flags;
	}

	private static int ScanExpression(Expr? expression) =>
		expression switch
		{
			null                                                                                                    => 0,
			BinaryExpr { Op: "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "^=" or "@=" or "<<=" or ">>=" } binary => ScanExpression(binary.Right),
			BinaryExpr binary                                                                                       => ScanExpression(binary.Left) | ScanExpression(binary.Right),
			InExpr inExpr                                                                                           => ScanExpression(inExpr.Expression) | ScanExpression(inExpr.Lower) | ScanExpression(inExpr.Upper),
			TernaryExpr ternary                                                                                     => ScanExpression(ternary.Condition) | ScanExpression(ternary.WhenTrue) | ScanExpression(ternary.WhenFalse),
			UnaryExpr unary                                                                                         => ScanExpression(unary.Expression),
			StringCastExpr cast                                                                                     => ScanExpression(cast.Expression),
			CastExpr cast                                                                                           => ScanExpression(cast.Expression),
			MemberExpr member                                                                                       => ScanExpression(member.Object),
			DynamicMemberExpr member                                                                                => ScanExpression(member.Object) | ScanExpression(member.Name),
			DynamicVarExpr dynamicVar                                                                               => ScanExpression(dynamicVar.Name),
			ArrayIndexExpr arrayIndex                                                                               => ScanExpression(arrayIndex.Target) | ScanExpression(arrayIndex.Index),
			MultiArrayIndexExpr arrayIndex                                                                          => ScanExpression(arrayIndex.Target) | ScanExpressions(arrayIndex.Indices),
			IdentifierExpr identifier                                                                               => EventFlags.GetValueOrDefault(identifier.Name),
			CallExpr call                                                                                           => ScanExpressions(call.Args),
			ChainedCallExpr call                                                                                    => ScanExpression(call.Call) | ScanExpressions(call.Args),
			MethodCallExpr call                                                                                     => ScanExpression(call.Object) | ScanExpressions(call.Args),
			DynamicMethodCallExpr call                                                                              => ScanExpression(call.Object) | ScanExpression(call.Name) | ScanExpressions(call.Args),
			NewObjectExpr newObject                                                                                 => ScanExpressions(newObject.Args),
			NewArrayExpr newArray                                                                                   => ScanExpressions(newArray.Dimensions),
			_                                                                                                       => 0,
		};
}