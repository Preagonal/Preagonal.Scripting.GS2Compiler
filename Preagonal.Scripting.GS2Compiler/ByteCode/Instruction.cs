namespace Preagonal.Scripting.GS2Compiler.ByteCode;

internal record struct Instruction(Opcode Op, int OperandOffset, int? OperandValue)
{
	public int VisitedBy;
}