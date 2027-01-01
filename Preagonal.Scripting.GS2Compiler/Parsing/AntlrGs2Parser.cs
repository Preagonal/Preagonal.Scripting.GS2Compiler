using System;
using System.Collections.Generic;
using Antlr4.Runtime;
using Antlr4.Runtime.Atn;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal static class AntlrGs2Parser
{
	public static ParseResult Parse(string code)
	{
		ParseResult result;
		try
		{
			result = Parse(code, PredictionMode.SLL, streaming: true);
		}
		catch (Exception ex) when (ex is FormatException or OverflowException)
		{
			// Finish parsing before reporting a numeric conversion error in an earlier declaration.
			result = Parse(code, PredictionMode.SLL, streaming: false);
		}

		// A failed lexer may have already consumed input. Retry with a fresh lexer and parser.
		return result.Program != null ? result : Parse(code, PredictionMode.LL, streaming: false);
	}

	private static ParseResult Parse(string code, PredictionMode mode, bool streaming)
	{
		try
		{
			var input    = CharStreams.fromString(code);
			var lexer    = streaming ? new VisibleLexer(input) : new GS2Lexer(input);
			var listener = new ThrowingErrorListener();
			lexer.RemoveErrorListeners();
			lexer.AddErrorListener(listener);
			ITokenStream tokens = streaming ? new UnbufferedTokenStream(lexer) : new CommonTokenStream(lexer);
			var          parser = new GS2Parser(tokens);
			parser.RemoveErrorListeners();
			parser.AddErrorListener(listener);
			parser.Interpreter.PredictionMode = mode;

			// Both error listeners throw ParseFailure before a syntax error can reach the builder.
			var declarations = streaming ? StreamDeclarations(parser) : parser.script().declaration();
			return new(new Gs2AstBuilder().Build(declarations), null);
		}
		catch (ParseFailure ex)
		{
			return new(null, SyntaxErrorMessage.Format(code, ex.Line));
		}
	}

	// Mirror the GS2 script rule (declaration* EOF) without retaining the whole parse tree.
	private static IEnumerable<GS2Parser.DeclarationContext> StreamDeclarations(GS2Parser parser)
	{
		// A declaration must consume at least one token or report a syntax error.
		while (parser.CurrentToken.Type != TokenConstants.EOF)
			yield return parser.declaration();
	}
}