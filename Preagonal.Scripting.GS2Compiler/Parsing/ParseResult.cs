using Preagonal.Scripting.GSAst;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal sealed record ParseResult(ProgramNode? Program, string? ErrorMessage);