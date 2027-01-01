using System.Collections.Generic;
using System.Linq;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.ExpressionAnalysis;
using static Preagonal.Scripting.GS2Compiler.Emission.BuiltInFunctions;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal sealed class VariableReferenceCollector(ScriptGrammar grammar)
{
	public IEnumerable<(Expr Expression, bool InLoop, bool Rebind)> Collect(AstNode node, bool inLoop = false)
	{
		if (grammar == ScriptGrammar.GS2 && node is ExprStmt unused && IsUnusedInlineExpression(unused.Expression)) yield break;
		if (grammar == ScriptGrammar.GS2 && node is WithStmt) yield break;
		if (grammar == ScriptGrammar.GS2 && node is StringCastExpr) yield break;
		if (grammar == ScriptGrammar.GS1 && IsGs1EmbeddedExpression(node)) yield break;
		if (grammar == ScriptGrammar.GS2 && IsGs2InlineExpression(node)) yield break;
		if (grammar == ScriptGrammar.GS2 && node is ForEachStmt { Name: MemberExpr { Object: IdentifierExpr { Name: "temp" } } loopName }) yield return (loopName, true, true);
		if (grammar == ScriptGrammar.GS2 && node is MethodCallExpr { Object: IdentifierExpr { Name: "this" or "thiso" } } method) yield return (new MemberExpr(method.Object, method.Name), inLoop, false);
		if (grammar == ScriptGrammar.GS2 && node is DynamicMemberExpr { Object: IdentifierExpr { Name: "this" } } dynamicMember) yield return (dynamicMember.Object, inLoop, false);
		if (grammar == ScriptGrammar.GS2 && node is DynamicMethodCallExpr { Object: IdentifierExpr { Name: "this" } } dynamicMethod) yield return (dynamicMethod.Object, inLoop, false);
		if (node is MemberExpr { Object: IdentifierExpr scope } member && (scope.Name == "this" || grammar == ScriptGrammar.GS2 && scope.Name is "temp" or "thiso"))
		{
			yield return (member, inLoop, false);
			yield break;
		}

		if (node is IdentifierExpr identifier && identifier.Name is not ("this" or "temp" or "thiso" or "playero" or "pi") && (grammar == ScriptGrammar.GS2 || identifier.Name != "params")) yield return (identifier, inLoop, false);
		if (node is CallExpr call &&
		    !BuiltInCalls.ContainsKey(call.Name) &&
		    !NonReversedBuiltInCalls.ContainsKey(call.Name) &&
		    call.Name is not ("arraylen" or "sarraylen" or "waitfor" or "sleep" or "setarray" or "makevar" or "format" or "strtofloat"))
			yield return (new IdentifierExpr(call.Name), inLoop, false);
		if (node is ForStmt { Init: { } init })
			foreach (var reference in Collect(init, true))
				yield return reference;
		foreach (var child in Children(node))
		foreach (var reference in Collect(child, inLoop || node is ForStmt or WhileStmt or ForEachStmt))
			yield return reference;
	}

	private static IEnumerable<AstNode> Children(AstNode node) =>
		node switch
		{
			ExprStmt statement          => [statement.Expression],
			ReturnStmt statement        => [statement.Expression],
			InlineStmt statement        => [statement.Statement],
			BlockStmt block             => block.Body,
			IfStmt conditional          => [conditional.Condition, .. conditional.ThenBody, .. conditional.ElseBody],
			ForStmt loop                => [.. new Expr?[] { loop.Condition, loop.Post }.OfType<Expr>(), .. loop.Body],
			WhileStmt loop              => [loop.Condition, .. loop.Body],
			ForEachStmt loop            => [loop.Name, loop.Source, .. loop.Body],
			SwitchStmt statement        => [statement.Expression, .. statement.Cases.SelectMany(item => item.Labels.OfType<Expr>().Cast<AstNode>().Concat(item.Body))],
			WithStmt statement          => [statement.Target, .. statement.Body],
			BinaryExpr binary           => [binary.Left, binary.Right],
			UnaryExpr unary             => [unary.Expression],
			TernaryExpr ternary         => [ternary.Condition, ternary.WhenTrue, ternary.WhenFalse],
			MemberExpr value            => [value.Object],
			DynamicMemberExpr value     => [value.Object, value.Name],
			DynamicVarExpr value        => [value.Name],
			ArrayIndexExpr value        => [value.Target, value.Index],
			MultiArrayIndexExpr value   => [value.Target, .. value.Indices],
			ArrayLiteralExpr value      => value.Values,
			InExpr value                => [.. new Expr?[] { value.Expression, value.Lower, value.Upper }.OfType<Expr>()],
			StringCastExpr value        => [value.Expression],
			CastExpr value              => [value.Expression],
			CallExpr value              => value.Args,
			MethodCallExpr value        => [value.Object, .. value.Args],
			DynamicMethodCallExpr value => [value.Object, .. value.Args],
			_                           => [],
		};
}