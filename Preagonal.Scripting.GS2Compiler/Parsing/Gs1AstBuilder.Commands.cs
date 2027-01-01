using System.Collections.Generic;
using System.Linq;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Parsing.ParserHelpers;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal sealed partial class Gs1AstBuilder
{
	private ExprStmt BuildCommand(GS1Parser.BuiltinCommandStatementContext context)
	{
		if (context is not GS1Parser.StatementBuiltInCommandContext command) throw Failure(context);
		var name                                                            = command.COMMAND().GetText().Trim();
		var args                                                            = command.builtInCommandExpression().Select(BuildBuiltInCommandExpression).ToList();
		var parameterStart                                                  = name switch { "triggeraction" => 3, "setshootparams" => 0, _ => args.Count };
		for (var i = 0; i < args.Count && i <= parameterStart; ++i) args[i] = TrimArgument(args[i]);
		return new((Expr?)BuildAssignmentCommand(command, name, args) ?? (Expr?)BuildStringListCommand(command, name, args) ?? new CallExpr(name, JoinParameters(args, parameterStart)));
	}

	private BinaryExpr? BuildAssignmentCommand(GS1Parser.StatementBuiltInCommandContext command, string name, List<Expr> args)
	{
		switch (name, args.Count)
		{
			case ("set" or "unset", 1):
				var flag = new DynamicVarExpr(new StringExpr(command.builtInCommandExpression(0).GetText().Trim()));
				return new(flag, "=", name == "set" ? new NumberExpr("1") : new StringExpr(""));
			case ("setstring", 2):
				return new(new DynamicVarExpr(BuildText(command.builtInCommandExpression(0))), "=", AsString(args[1]) with { IsGs1Embedded = true });
			case ("setplayerprop", 2) when BuildText(command.builtInCommandExpression(0)) is var property and (MemberExpr or ArrayIndexExpr):
				return new(property, "=", AsString(args[1])) { IsGs1Embedded = true };
			case ("setcharprop", 2) when BuildText(command.builtInCommandExpression(0)) is MemberExpr { Object: IdentifierExpr { Name: "player" } } property:
				return new(new IdentifierExpr(property.Name), "=", AsString(args[1])) { IsGs1Embedded = true };
			case ("tokenize", 1):
				return new(new IdentifierExpr("tokens"), "=", new MethodCallExpr(args[0], "tokenize", []) { IsGs1Embedded = true });
			default:
				return null;
		}
	}

	private MethodCallExpr? BuildStringListCommand(GS1Parser.StatementBuiltInCommandContext command, string name, List<Expr> args) =>
		(name, args.Count) switch
		{
			("addstring", 2)     => new(BuildStringList(command), "add", [AsString(args[1])]),
			("deletestring", 2)  => new(BuildStringList(command), "delete", [new CastExpr("float", args[1])]),
			("replacestring", 3) => new(BuildStringList(command), "replace", [new CastExpr("float", args[1]), AsString(args[2])]) { IsGs1Embedded = true },
			("removestring", 2)  => new(BuildStringList(command), "remove", [AsString(args[1])]) { IsGs1Embedded                                  = true },
			_                    => null,
		};

	private DynamicVarExpr BuildStringList(GS1Parser.StatementBuiltInCommandContext command) => new(BuildText(command.builtInCommandExpression(0)));

	private static List<Expr> JoinParameters(List<Expr> args, int parameterStart)
	{
		if (args.Count <= parameterStart + 1) return args;
		var parameters                                                     = args[parameterStart];
		foreach (var argument in args.Skip(parameterStart + 1)) parameters = AppendParameterText(AppendText(parameters, new StringExpr(",")), argument);
		return [.. args.Take(parameterStart), parameters];
	}

	private static Expr AsString(Expr expression) => expression is StringExpr or StringCastExpr or BinaryExpr { Op: "@" } ? expression : new StringCastExpr(expression);

	// The grammar splits comma-separated parameters, but GS1 passes one interpolated string.
	private static Expr AppendParameterText(Expr left, Expr right) => right is BinaryExpr { Op: "@" } text ? AppendParameterText(AppendParameterText(left, text.Left), text.Right) : AppendText(left, right);

	private static Expr TrimArgument(Expr expression) =>
		expression switch
		{
			StringExpr str                                           => new StringExpr(str.Value.TrimStart(' ', '\t')),
			BinaryExpr { Op: "@", Left: var left, Right: var right } => TrimArgument(left) is StringExpr { Value.Length: 0 } ? right : new BinaryExpr(TrimArgument(left), "@", right),
			_                                                        => expression,
		};

	private Expr BuildBuiltInCommandExpression(GS1Parser.BuiltInCommandExpressionContext context)
	{
		if (context.special_literal() is { } specialLiteral) return BuildSpecialLiteral(specialLiteral);
		if (context.expression() is { } expression) return BuildExpression(expression);
		throw Failure(context);
	}

	private static ExprStmt BuildUserFunctionCall(GS1Parser.UserFunctionStatementContext context)
	{
		if (context is not GS1Parser.StatementUserFunctionCallContext call) throw Failure(context);
		return new(new CallExpr(call.compound_identifier().GetText(), []));
	}
}