using Antlr4.Runtime;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

// UnbufferedTokenStream includes hidden tokens unless the lexer filters them.
internal sealed class VisibleLexer(ICharStream input) : GS2Lexer(input)
{
	public override IToken NextToken()
	{
		IToken token;
		do token = base.NextToken();
		while (token.Channel != DefaultTokenChannel && token.Type != TokenConstants.EOF);
		return token;
	}
}