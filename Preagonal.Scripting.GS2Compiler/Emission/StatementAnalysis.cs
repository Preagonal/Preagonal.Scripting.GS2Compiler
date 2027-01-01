using System.Collections.Generic;
using Preagonal.Scripting.GSAst;

namespace Preagonal.Scripting.GS2Compiler.Emission;

internal static class StatementAnalysis
{
	public static bool DefinitelyReturns(Stmt statement) =>
		statement switch
		{
			ReturnStmt                 => true,
			InlineStmt inlineStatement => DefinitelyReturns(inlineStatement.Statement),
			BlockStmt blockStatement   => LastMeaningfulStatement(blockStatement.Body) is { } lastStatement && DefinitelyReturns(lastStatement),
			IfStmt ifStatement         => ifStatement.HasElse && BodyDefinitelyReturns(ifStatement.ThenBody) && BodyDefinitelyReturns(ifStatement.ElseBody),
			_                          => false,
		};

	private static bool BodyDefinitelyReturns(List<Stmt> body) => LastMeaningfulStatement(body) is { } lastStatement && DefinitelyReturns(lastStatement);

	public static Stmt? LastMeaningfulStatement(List<Stmt> body)
	{
		for (var i = body.Count - 1; i >= 0; --i)
			if (body[i] is not BlockStmt { Body.Count: 0 })
				return body[i];
		return null;
	}
}