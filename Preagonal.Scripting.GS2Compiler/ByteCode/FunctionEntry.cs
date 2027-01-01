namespace Preagonal.Scripting.GS2Compiler.ByteCode;

internal sealed record FunctionEntry(string Name, string HashName, bool Qualified, int OpIndex, int JmpLoc);