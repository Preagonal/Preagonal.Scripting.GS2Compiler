namespace Preagonal.Scripting.GS2Compiler.Emission;

/// <summary>Describes how the surrounding code uses an expression.</summary>
internal readonly record struct EmitOptions(
	bool CopyAssignmentTarget,
	bool LogicalInline,
	int SuppressedLogicalPatchOffset,
	bool ControlLogical,
	bool NegatedLogical,
	bool PreservePostfixValue,
	bool LeftNegatedControlAnd
)
{
	/// <summary>The value of the expression is used on its own.</summary>
	public static EmitOptions Value { get; } = new(
		false,
		true,
		0,
		false,
		false,
		true,
		false
	);

	/// <summary>The expression is an operand of a logical operation or a condition.</summary>
	public static EmitOptions Operand { get; } = Value with { LogicalInline = false };

	/// <summary>The expression decides whether a statement runs.</summary>
	public static EmitOptions Control { get; } = Operand with { ControlLogical = true };
}