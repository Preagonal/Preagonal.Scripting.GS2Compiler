using System.IO;
using Antlr4.Runtime;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal sealed class ThrowingErrorListener : IAntlrErrorListener<int>, IAntlrErrorListener<IToken>
{
	public void SyntaxError(
		TextWriter output,
		IRecognizer recognizer,
		int offendingSymbol,
		int line,
		int charPositionInLine,
		string msg,
		RecognitionException e
	) =>
		throw new ParseFailure(line);

	public void SyntaxError(
		TextWriter output,
		IRecognizer recognizer,
		IToken offendingSymbol,
		int line,
		int charPositionInLine,
		string msg,
		RecognitionException e
	) =>
		throw new ParseFailure(line);
}