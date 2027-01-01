using Antlr4.Runtime;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal static class AntlrGs1Parser
{
	public static ParseResult Parse(string code)
	{
		try
		{
			var input    = CharStreams.fromString(code);
			var lexer    = new GS1Lexer(input);
			var tokens   = new CommonTokenStream(lexer);
			var parser   = new GS1Parser(tokens);
			var listener = new ThrowingErrorListener();
			lexer.RemoveErrorListeners();
			parser.RemoveErrorListeners();
			lexer.AddErrorListener(listener);
			parser.AddErrorListener(listener);
			var program = parser.program();
			return parser.NumberOfSyntaxErrors == 0 ? new(new Gs1AstBuilder(code).Build(program), null) : new(null, SyntaxErrorMessage.Format(code, 1));
		}
		catch (ParseFailure ex)
		{
			return new(null, SyntaxErrorMessage.Format(code, ex.Line));
		}
	}
}