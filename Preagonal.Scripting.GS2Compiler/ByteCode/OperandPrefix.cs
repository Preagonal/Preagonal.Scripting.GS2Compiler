namespace Preagonal.Scripting.GS2Compiler.ByteCode;

/// <summary>Marks the type and size of the operand that follows an opcode.</summary>
internal static class OperandPrefix
{
	public const byte IndexByte   = 0xF0;
	public const byte IndexShort  = 0xF1;
	public const byte IndexInt    = 0xF2;
	public const byte NumberByte  = 0xF3;
	public const byte NumberShort = 0xF4;
	public const byte NumberInt   = 0xF5;
	public const byte Double      = 0xF6;
}