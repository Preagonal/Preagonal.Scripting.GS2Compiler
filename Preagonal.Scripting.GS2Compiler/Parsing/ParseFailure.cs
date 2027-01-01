using System;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal sealed class ParseFailure(int line) : Exception
{
	public int Line { get; } = line;
}