using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Emission.ExpressionAnalysis;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal sealed class CallDetector(ScriptGrammar grammar)
{
	public bool ContainsCall(Stmt statement) =>
		statement switch
		{
			ExprStmt expr when grammar == ScriptGrammar.GS2 && IsUnusedInlineExpression(expr.Expression) => false,
			ExprStmt expr => ContainsCall(expr.Expression),
			InlineStmt stmt => ContainsCall(stmt.Statement),
			BlockStmt stmt => stmt.Body.Exists(ContainsCall),
			ReturnStmt expr => ContainsCall(expr.Expression),
			IfStmt stmt => stmt.ThenBody.Exists(ContainsCall) || stmt.ElseBody.Exists(ContainsCall) || ContainsCall(stmt.Condition),
			ForStmt stmt => (stmt.Init != null && ContainsCall(stmt.Init)) || ContainsCall(stmt.Condition) || (stmt.Post != null && ContainsCall(stmt.Post)) || stmt.Body.Exists(ContainsCall),
			ForEachStmt stmt => ContainsCall(stmt.Name) || ContainsCall(stmt.Source) || stmt.Body.Exists(ContainsCall) || stmt.Body.Exists(s => s is NewStmt),
			WhileStmt stmt => ContainsCall(stmt.Condition) || stmt.Body.Exists(ContainsCall),
			WithStmt stmt => ContainsCall(stmt.Target) || stmt.Body.Exists(ContainsCall),
			SwitchStmt stmt => ContainsCall(stmt.Expression) || stmt.Cases.Exists(c => c.Body.Exists(ContainsCall) || c.Labels.Exists(label => label != null && ContainsCall(label))),
			NewStmt stmt => stmt.Args.Exists(ContainsCall) || stmt.Body.Exists(ContainsCall),
			_ => false,
		};

	private bool ContainsCall(Expr expr) =>
		expr switch
		{
			CallExpr call when grammar == ScriptGrammar.GS2 && IsGs2InlineExpression(call)         => call.Args.Exists(ContainsCall),
			MethodCallExpr call when grammar == ScriptGrammar.GS2 && IsGs2InlineExpression(call)   => false,
			MethodCallExpr { Name: "indices", Args.Count: 1 } call                                 => ContainsCall(call.Object) || call.Args.Exists(ContainsCall),
			CallExpr call when grammar == ScriptGrammar.GS1 && IsGs1EmbeddedExpression(call)       => call.Args.Exists(ContainsCall),
			MethodCallExpr call when grammar == ScriptGrammar.GS1 && IsGs1EmbeddedExpression(call) => ContainsCall(call.Object) || call.Args.Exists(ContainsCall),
			CallExpr                                                                               => true,
			ChainedCallExpr                                                                        => true,
			MethodCallExpr                                                                         => true,
			DynamicMethodCallExpr                                                                  => true,
			LambdaExpr lambda when grammar == ScriptGrammar.GS2                                    => lambda.Body.Exists(ContainsCall),
			NewObjectExpr obj                                                                      => grammar == ScriptGrammar.GS1 ? obj.Args.Count > 0 : obj.Args.Exists(ContainsCall),
			InExpr inExpr                                                                          => ContainsCall(inExpr.Expression) || ContainsCall(inExpr.Lower) || (inExpr.Upper != null && ContainsCall(inExpr.Upper)),
			TernaryExpr ternary                                                                    => ContainsCall(ternary.Condition) || ContainsCall(ternary.WhenTrue) || ContainsCall(ternary.WhenFalse),
			BinaryExpr binary                                                                      => ContainsCall(binary.Left) || ContainsCall(binary.Right),
			UnaryExpr unary                                                                        => ContainsCall(unary.Expression),
			StringCastExpr cast                                                                    => ContainsCall(cast.Expression),
			CastExpr cast                                                                          => ContainsCall(cast.Expression),
			MemberExpr member                                                                      => ContainsCall(member.Object),
			DynamicMemberExpr member                                                               => ContainsCall(member.Object) || ContainsCall(member.Name),
			DynamicVarExpr dynamicVar                                                              => ContainsCall(dynamicVar.Name),
			ArrayIndexExpr index                                                                   => ContainsCall(index.Target) || ContainsCall(index.Index),
			MultiArrayIndexExpr index                                                              => ContainsCall(index.Target) || index.Indices.Exists(ContainsCall),
			_                                                                                      => false,
		};
}