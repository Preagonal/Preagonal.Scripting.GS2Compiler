using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Parsing.ParserHelpers;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal sealed class Gs1AstBuilder
{
	private readonly bool _foldConditions;
	private          bool _comparisonContext;

	public Gs1AstBuilder(string code, bool foldConditions = true)
	{
		_               = code;
		_foldConditions = foldConditions;
	}

	public ProgramNode Build(GS1Parser.ProgramContext context)
	{
		List<ProgramItem> items         = [];
		var               gs1EventFlags = 0;
		var               eventBuilder  = new Gs1AstBuilder("", false);
		foreach (var block in context.block())
		{
			if (SingleStatement(block)?.functionDefinition() is { } functionDefinition) items.Add(new FunctionItem(BuildFunction(functionDefinition)));
			else
			{
				var statement = new BlockStmt(BuildBlock(block));
				// Official event flags include references removed by constant-condition folding.
				gs1EventFlags |= Gs1EventFlagScanner.Scan(new BlockStmt(eventBuilder.BuildBlock(block)));
				items.Add(new StatementItem(statement));
			}
		}

		return new([], [], items, gs1EventFlags);
	}

	private static GS1Parser.StatementContext? SingleStatement(GS1Parser.BlockContext context) => context.statement().Length == 1 && context.GetChild(0) is GS1Parser.StatementContext ? context.statement(0) : null;

	private FunctionNode BuildFunction(GS1Parser.FunctionDefinitionContext context)
	{
		if (context is not GS1Parser.StatementFunctionDefinitionContext functionDefinition) throw Failure(context);
		var (name, objectName) = SplitFunctionName(functionDefinition.compound_identifier().GetText());
		return new(name, objectName, false, [], BuildBlock(functionDefinition.block()));
	}

	private List<Stmt> BuildBlock(GS1Parser.BlockContext context)
	{
		List<Stmt> statements = [];
		foreach (var statement in context.statement())
		{
			var built = BuildStatement(statement);
			if (built is BlockStmt { Body.Count: 0 }) continue;
			statements.Add(built);
		}

		return statements;
	}

	private Stmt BuildStatement(GS1Parser.StatementContext context)
	{
		if (IsEmptyStatement(context)) return new BlockStmt([]);
		if (context.ifStatement() is { } ifStatement) return BuildIf(ifStatement);
		if (context.forStatement() is { } forStatement) return BuildFor(forStatement);
		if (context.whileStatement() is { } whileStatement) return BuildWhile(whileStatement);
		if (context.withStatement() is { } withStatement) return BuildWith(withStatement);
		if (context.functionDefinition() is { } functionDefinition) return new ExprStmt(new CallExpr(BuildFunction(functionDefinition).Name, []));
		if (context.flowStatement() is { } flowStatement) return BuildFlow(flowStatement);
		if (context.builtinCommandStatement() is { } commandStatement) return BuildCommand(commandStatement);
		if (context.userFunctionStatement() is { } userFunctionStatement) return BuildUserFunctionCall(userFunctionStatement);
		if (context.assignmentStatement() is { } assignmentStatement) return new ExprStmt(BuildAssignmentStatement(assignmentStatement));
		if (context.expression() is { } expression) return new ExprStmt(BuildExpression(expression));
		throw Failure(context);
	}

	private static bool IsEmptyStatement(GS1Parser.StatementContext context) => context.END() != null && context.ChildCount == 1;

	private Stmt BuildIf(GS1Parser.IfStatementContext context)
	{
		if (context is not GS1Parser.StatementIfContext ifStatement) throw Failure(context);
		var blocks    = ifStatement.block();
		var hasElse   = blocks.Length > 1;
		var condition = BuildCondition(ifStatement.expression());
		if (_foldConditions && ConstantTruth(condition) is { } truth) return new BlockStmt(truth ? BuildBlock(blocks[0]) : hasElse ? BuildBlock(blocks[1]) : []);
		return new IfStmt(condition, BuildBlock(blocks[0]), hasElse ? BuildBlock(blocks[1]) : [], hasElse);
	}

	private ForStmt BuildFor(GS1Parser.ForStatementContext context)
	{
		if (context is not GS1Parser.StatementForContext forStatement) throw Failure(context);
		var   assignments     = forStatement.assignmentStatement();
		var   expressions     = forStatement.expression();
		Expr? init            = null;
		Expr? post            = null;
		var   expressionIndex = 0;
		if (assignments.Length > 0 && assignments[0].Start.TokenIndex < forStatement.END(0).Symbol.TokenIndex) init                                  = BuildAssignmentStatement(assignments[0]);
		else if (expressions.Length > expressionIndex && expressions[expressionIndex].Start.TokenIndex < forStatement.END(0).Symbol.TokenIndex) init = BuildExpression(expressions[expressionIndex++]);
		var condition = expressions.Length > expressionIndex && expressions[expressionIndex].Start.TokenIndex < forStatement.END(1).Symbol.TokenIndex ? BuildExpression(expressions[expressionIndex++]) : new BoolExpr(true);
		if (assignments.Length > 0 && assignments[^1].Start.TokenIndex > forStatement.END(1).Symbol.TokenIndex) post = BuildAssignmentStatement(assignments[^1]);
		else if (expressions.Length > expressionIndex) post                                                          = BuildExpression(expressions[expressionIndex]);
		return new(init, condition, post, BuildBlock(forStatement.block()));
	}

	private WhileStmt BuildWhile(GS1Parser.WhileStatementContext context)
	{
		if (context is not GS1Parser.StatementWhileContext whileStatement) throw Failure(context);
		return new(BuildCondition(whileStatement.expression()), BuildBlock(whileStatement.block()));
	}

	private Stmt BuildWith(GS1Parser.WithStatementContext context)
	{
		if (context is not GS1Parser.StatementWithContext withStatement) throw Failure(context);
		return new WithStmt(BuildExpression(withStatement.expression()), BuildBlock(withStatement.block()));
	}

	private static Stmt BuildFlow(GS1Parser.FlowStatementContext context) =>
		context switch
		{
			GS1Parser.FlowReturnContext   => new ReturnStmt(new NumberExpr("0")),
			GS1Parser.FlowBreakContext    => new BreakStmt(),
			GS1Parser.FlowContinueContext => new ContinueStmt(),
			_                             => throw Failure(context),
		};

	private BinaryExpr BuildAssignmentStatement(GS1Parser.AssignmentStatementContext context)
	{
		if (context is not GS1Parser.StatementAssignmentContext assignment) throw Failure(context);
		return new(BuildIdentifierAccess(assignment.identifier_access()), NormalizeOperator(assignment.assignment_operator().GetText()), BuildExpression(assignment.expression()));
	}

	private ExprStmt BuildCommand(GS1Parser.BuiltinCommandStatementContext context)
	{
		if (context is not GS1Parser.StatementBuiltInCommandContext command) throw Failure(context);
		var name                                                            = command.COMMAND().GetText().Trim();
		var args                                                            = command.builtInCommandExpression().Select(BuildBuiltInCommandExpression).ToList();
		var parameterStart                                                  = name switch { "triggeraction" => 3, "setshootparams" => 0, _ => args.Count };
		for (var i = 0; i < args.Count && i <= parameterStart; ++i) args[i] = TrimArgument(args[i]);
		if (name is "set" or "unset" && args.Count == 1)
		{
			var target = new DynamicVarExpr(new StringExpr(command.builtInCommandExpression(0).GetText().Trim()));
			return new(new BinaryExpr(target, "=", name == "set" ? new NumberExpr("1") : new StringExpr("")));
		}

		if (name == "setstring" && args.Count == 2)
		{
			var target = new DynamicVarExpr(BuildText(command.builtInCommandExpression(0)));
			return new(new BinaryExpr(target, "=", AsString(args[1]) with { IsGs1Embedded = true }));
		}

		if (name == "setplayerprop" && args.Count == 2)
		{
			var target = BuildText(command.builtInCommandExpression(0));
			if (target is MemberExpr or ArrayIndexExpr) return new(new BinaryExpr(target, "=", AsString(args[1])) { IsGs1Embedded = true });
		}

		if (name == "tokenize" && args.Count == 1)
			return new(new BinaryExpr(new IdentifierExpr("tokens"), "=", new MethodCallExpr(args[0], "tokenize", []) { IsGs1Embedded = true }));
		if (name == "setcharprop" && args.Count == 2 && BuildText(command.builtInCommandExpression(0)) is MemberExpr { Object: IdentifierExpr { Name: "player" } } characterProperty)
			return new(new BinaryExpr(new IdentifierExpr(characterProperty.Name), "=", AsString(args[1])) { IsGs1Embedded = true });
		if (name is "addstring" or "deletestring" && args.Count == 2)
			return new(new MethodCallExpr(new DynamicVarExpr(BuildText(command.builtInCommandExpression(0))), name == "addstring" ? "add" : "delete", [name == "addstring" ? AsString(args[1]) : new CastExpr("float", args[1])]));
		if (name == "replacestring" && args.Count == 3)
			return new(new MethodCallExpr(new DynamicVarExpr(BuildText(command.builtInCommandExpression(0))), "replace", [new CastExpr("float", args[1]), AsString(args[2])]) { IsGs1Embedded = true });
		if (name == "removestring" && args.Count == 2)
			return new(new MethodCallExpr(new DynamicVarExpr(BuildText(command.builtInCommandExpression(0))), "remove", [AsString(args[1])]) { IsGs1Embedded = true });
		if (args.Count > parameterStart + 1)
		{
			var parameters                                                     = args[parameterStart];
			foreach (var argument in args.Skip(parameterStart + 1)) parameters = AppendParameterText(AppendText(parameters, new StringExpr(",")), argument);
			args = [.. args.Take(parameterStart), parameters];
		}

		return new(new CallExpr(name, args));
	}

	private static Expr AsString(Expr expression) => expression is StringExpr or StringCastExpr or BinaryExpr { Op: "@" } ? expression : new StringCastExpr(expression);

	// The grammar splits comma-separated parameters, but GS1 passes one interpolated string.
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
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

	private ExprStmt BuildUserFunctionCall(GS1Parser.UserFunctionStatementContext context)
	{
		if (context is not GS1Parser.StatementUserFunctionCallContext call) throw Failure(context);
		return new(new CallExpr(call.compound_identifier().GetText(), []));
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private Expr BuildCondition(GS1Parser.ExpressionContext context)
	{
		var comparisonContext = _comparisonContext;
		_comparisonContext = true;
		try
		{
			return AsBooleanOperand(BuildExpression(context));
		}
		finally
		{
			_comparisonContext = comparisonContext;
		}
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private static Expr AsBooleanOperand(Expr expression) => expression is IdentifierExpr { Name: "timeout" } ? new IdentifierExpr("istimeout") : expression;

	private Expr BuildExpression(GS1Parser.ExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionTernaryContext ternary) throw Failure(context);
		if (ternary.legacyEqualityExpression() is not GS1Parser.ExpressionLegacyEqualityContext equality) throw Failure(context);
		var    comparisonContext = _comparisonContext;
		var    operandContexts   = equality.logicalOrExpression();
		Expr[] operands;
		if (operandContexts.Length > 1) _comparisonContext = false;
		try
		{
			operands = [.. operandContexts.Select(BuildLogicalOr)];
		}
		finally
		{
			_comparisonContext = comparisonContext;
		}

		var expression = operands[0];
		if (operands.Length > 1)
		{
			var right                                           = operands[^1];
			for (var i = operands.Length - 2; i > 0; --i) right = new BinaryExpr(operands[i], "=", right);
			expression = new BinaryExpr(expression, comparisonContext ? "==" : "=", right);
		}

		var branches = ternary.expression();
		for (var i = 0; i + 1 < branches.Length; i += 2)
			expression = new TernaryExpr(AsBooleanOperand(expression), BuildExpression(branches[i]), BuildExpression(branches[i + 1]));
		return expression;
	}

	private Expr BuildLogicalOr(GS1Parser.LogicalOrExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionLogicOrContext logicalOr) throw Failure(context);
		return logicalOr.ChildCount == 1 ? BuildLogicalAnd(logicalOr.logicalAndExpression(0)) : BuildBinaryChain(logicalOr, logicalOr.logicalAndExpression(), BuildLogicalAnd);
	}

	private Expr BuildLogicalAnd(GS1Parser.LogicalAndExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionLogicAndContext logicalAnd) throw Failure(context);
		return logicalAnd.ChildCount == 1 ? BuildEquality(logicalAnd.equalityExpression(0)) : BuildBinaryChain(logicalAnd, logicalAnd.equalityExpression(), BuildEquality);
	}

	private Expr BuildEquality(GS1Parser.EqualityExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionEqualityContext equality) throw Failure(context);
		return equality.ChildCount == 1 ? BuildRelational(equality.relationalExpression(0)) : BuildBinaryChain(equality, equality.relationalExpression(), BuildRelational);
	}

	private Expr BuildRelational(GS1Parser.RelationalExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionRelationalContext relational) throw Failure(context);
		return relational.ChildCount == 1 ? BuildIn(relational.inExpression(0)) : BuildBinaryChain(relational, relational.inExpression(), BuildIn);
	}

	private Expr BuildAdditive(GS1Parser.AdditiveExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionAdditiveContext additive) throw Failure(context);
		return BuildBinaryChildren(
			additive,
			child => child switch
			{
				GS1Parser.MultiplicativeExpressionContext multiplicative => BuildMultiplicative(multiplicative),
				ITerminalNode { Symbol.Type: GS1Parser.LITERAL } literal => BuildLiteral(literal.GetText()),
				_                                                        => null,
			}
		);
	}

	private Expr BuildMultiplicative(GS1Parser.MultiplicativeExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionMultiplicativeContext multiplicative) throw Failure(context);
		return BuildBinaryChildren(
			multiplicative,
			child => child switch
			{
				GS1Parser.ModuloExpressionContext modulo                 => BuildModulo(modulo),
				ITerminalNode { Symbol.Type: GS1Parser.LITERAL } literal => BuildLiteral(literal.GetText()),
				_                                                        => null,
			}
		);
	}

	private Expr BuildModulo(GS1Parser.ModuloExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionModuloContext modulo) throw Failure(context);
		return BuildBinaryChildren(
			modulo,
			child => child switch
			{
				GS1Parser.ExponentiationExpressionContext exponentiation => BuildExponentiation(exponentiation),
				ITerminalNode { Symbol.Type: GS1Parser.LITERAL } literal => BuildLiteral(literal.GetText()),
				_                                                        => null,
			}
		);
	}

	private Expr BuildIn(GS1Parser.InExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionInContext inExpression) throw Failure(context);
		var subjects = inExpression.additiveExpression().Select(BuildAdditive).ToList();
		var left     = subjects.Count == 1 ? subjects[0] : new ArrayLiteralExpr(subjects);
		if (inExpression.OP_IN() == null) return left;
		if (inExpression.range_literal() is { } rangeLiteral)
		{
			if (rangeLiteral is not GS1Parser.RangeLiteralContext range) throw Failure(rangeLiteral);
			var expressions = range.expression();
			return new InExpr(left, BuildExpression(expressions[0]), BuildExpression(expressions[1])) { LowerExclusive = range.OP_LESS() != null, UpperExclusive = range.OP_GREAT() != null };
		}

		return new InExpr(left, BuildPrimary(inExpression.primaryExpression()), null);
	}

	private Expr BuildExponentiation(GS1Parser.ExponentiationExpressionContext context)
	{
		if (context is not GS1Parser.ExpressionExponentiationContext exponentiation) throw Failure(context);
		return exponentiation.ChildCount == 1 ? BuildUnary(exponentiation.unaryExpression(0)) : BuildBinaryChain(exponentiation, exponentiation.unaryExpression(), BuildUnary);
	}

	private Expr BuildUnary(GS1Parser.UnaryExpressionContext context)
	{
		if (context is GS1Parser.IgnoreExpressionUnaryPrimaryContext primary) return BuildPostfix(primary.postfixExpression());
		if (context is not GS1Parser.ExpressionUnaryContext unary) throw Failure(context);
		var op                    = unary.GetChild(0).GetText();
		var expression            = BuildUnary(unary.unaryExpression());
		if (op == "!") expression = AsBooleanOperand(expression);
		if (op == "-" && expression is BoolExpr boolean) return new NumberExpr(boolean.Value ? "-1" : "0");
		if (op == "-" && expression is NumberExpr number)
			return new NumberExpr((-double.Parse(number.Text, CultureInfo.InvariantCulture)).ToString("G", CultureInfo.InvariantCulture));
		return op == "+" ? expression : new UnaryExpr(op, expression);
	}

	private Expr BuildPostfix(GS1Parser.PostfixExpressionContext context)
	{
		if (context is GS1Parser.IgnoreExpressionPostfixPrimaryContext primary) return BuildPrimary(primary.primaryExpression());
		if (context is not GS1Parser.ExpressionPostfixContext postfix) throw Failure(context);
		return new UnaryExpr(postfix.GetChild(1).GetText(), BuildPrimary(postfix.primaryExpression()), true);
	}

	private Expr BuildPrimary(GS1Parser.PrimaryExpressionContext context)
	{
		if (context.expression() is { } expression) return BuildExpression(expression);
		if (context.RAWMESSAGECODE() != null) return new StringExpr(context.GetText());
		if (context.builtin_function() is { } builtInFunction) return BuildBuiltInFunction(builtInFunction);
		if (context.array_literal() is { } arrayLiteral) return BuildArrayLiteral(arrayLiteral);
		if (context.literal_literal() is { } literalLiteral) return BuildLiteralLiteral(literalLiteral);
		if (context.identifier_access() is { } identifierAccess) return BuildIdentifierAccess(identifierAccess);
		if (context.compound_string() is { } compoundString) return BuildCompoundString(compoundString);
		throw Failure(context);
	}

	private Expr BuildBuiltInFunction(GS1Parser.Builtin_functionContext context)
	{
		if (context is not GS1Parser.BuiltInFunctionCallContext call) throw Failure(context);
		var args = call.expression().Select(BuildExpression).Select(TrimArgument).ToList();
		if (call.FUNCTION().GetText() == "playersays")
		{
			for (var i = 0; i < args.Count; ++i)
			{
				var text = call.expression(i).GetText().Trim();
				if (text.StartsWith('"'))
				{
					var lexer                                                                                    = new GS2Lexer(CharStreams.fromString(text));
					var literal                                                                                  = lexer.NextToken();
					if (literal.Type == GS2Lexer.STRING && lexer.NextToken().Type == TokenConstants.EOF) args[i] = new StringExpr(literal.Text);
					continue;
				}

				try
				{
					// Parentheses select expression lexing even for names shared with commands.
					var lexer    = new GS1Lexer(CharStreams.fromString("(" + text + ")"));
					var tokens   = new CommonTokenStream(lexer);
					var parser   = new GS1Parser(tokens);
					var listener = new ThrowingErrorListener();
					lexer.RemoveErrorListeners();
					parser.RemoveErrorListeners();
					lexer.AddErrorListener(listener);
					parser.AddErrorListener(listener);
					var expression = parser.expression();
					if (tokens.LA(1) != TokenConstants.EOF) continue;
					var terminals = tokens.GetTokens().Where(token => token.Channel == TokenConstants.DefaultChannel).ToArray();
					// Do not merge free-text words into a compound identifier.
					if (terminals.Zip(terminals.Skip(1)).Any(pair => pair.First.Type == GS1Lexer.IDENTIFIER && pair.Second.Type == GS1Lexer.IDENTIFIER)) continue;
					args[i] = BuildExpression(expression);
				}
				catch (ParseFailure)
				{
					// Unquoted phrases remain a supported local extension.
				}
			}
		}

		if (call.FUNCTION().GetText() == "strequals" && args.Count == 2)
		{
			return new BinaryExpr(args[0], "==", args[1]);
		}

		if (call.FUNCTION().GetText() == "hasweapon") return new BinaryExpr(new CallExpr("findweapon", args), "!=", new NullExpr());
		if (call.FUNCTION().GetText() == "strlen" && args.Count == 1) return new MethodCallExpr(args[0], "length", []) { IsGs1Embedded                      = true };
		if (call.FUNCTION().GetText() == "startswith" && args.Count == 2) return new MethodCallExpr(args[1], "starts", [AsString(args[0])]) { IsGs1Embedded = true };
		if (call.FUNCTION().GetText() == "strcontains" && args.Count == 2) return new CallExpr("contains", args);
		if (call.FUNCTION().GetText() == "indexof" && args.Count == 2) return new MethodCallExpr(args[1], "pos", [args[0]]) { IsGs1Embedded = true };
		if (call.FUNCTION().GetText() == "lindexof" && args.Count == 2) return new MethodCallExpr(new DynamicVarExpr(BuildText(call.expression(1))), "index", [args[0]]);
		if (call.FUNCTION().GetText() == "sarraylen" && args.Count == 1) return new CallExpr("arraylen", [new DynamicVarExpr(BuildText(call.expression(0)))]);
		var name = NormalizeBuiltInFunctionName(call.FUNCTION().GetText());
		return new CallExpr(name, args);
	}

	private static string NormalizeBuiltInFunctionName(string name) =>
		name switch
		{
			"hasweapon" => "findweapon",
			"onmapx"    => "getmapx",
			"onmapy"    => "getmapy",
			"imgwidth"  => "getimgwidth",
			"imgheight" => "getimgheight",
			"ascii"     => "getascii",
			"keycode"   => "getkeycode",
			_           => name,
		};

	private Expr BuildIdentifierAccess(GS1Parser.Identifier_accessContext context)
	{
		if (context is not GS1Parser.IdentifierAccessContext access) throw Failure(context);
		var values = access.identifier_value();
		var (name, indices) = BuildIdentifierValue(values[0]);
		var identifier = ((GS1Parser.IdentifierValueContext)values[0]).compound_identifier();
		var expression = identifier.ChildCount == 1 && identifier.GetChild(0) is GS1Parser.MessageCodeContext message ? ApplyIndices(BuildMessageCode(message), indices) : BuildDottedIdentifier(name, indices);
		for (var i = 1; i < values.Length; ++i)
		{
			(name, indices) = BuildIdentifierValue(values[i]);
			expression      = BuildDottedMember(expression, name, indices);
		}

		return expression;
	}

	private (string Name, List<Expr> Indices) BuildIdentifierValue(GS1Parser.Identifier_valueContext context)
	{
		if (context is not GS1Parser.IdentifierValueContext value) throw Failure(context);
		return (value.compound_identifier().GetText(), [.. value.expression().Select(BuildExpression)]);
	}

	private static Expr BuildDottedIdentifier(string name, List<Expr> indices)
	{
		var playerMember = name switch
		{
			"playerx"           => "x",
			"playery"           => "y",
			"playerz"           => "z",
			"playerdir"         => "dir",
			"playersprite"      => "sprite",
			"playerswordpower"  => "swordpower",
			"playershieldpower" => "shieldpower",
			"playerglovepower"  => "glovepower",
			"playerbombs"       => "bombs",
			"playerdarts"       => "darts",
			"playerhearts"      => "hearts",
			"playerhurtpower"   => "hurtpower",
			"playerfullhearts"  => "fullhearts",
			"playerrupees"      => "rupees",
			"playerap"          => "ap",
			"playerid"          => "id",
			"playerattachid"    => "attachid",
			"playerpaused"      => "paused",
			"playermp"          => "mp",
			"playerfreezetime"  => "freezetime",
			_                   => null,
		};
		if (playerMember != null) return ApplyIndices(new MemberExpr(new IdentifierExpr("player"), playerMember), indices);
		if (name is "npcscount" or "compuscount" or "playerscount" or "bombscount" or "itemscount" or "tokenscount" or "arrowscount" or "exploscount")
			return new CallExpr("arraylen", [new IdentifierExpr(name[..^5])]);
		if (name == "weaponscount") return new CallExpr("arraylen", [new MemberExpr(new IdentifierExpr("player"), "weapons")]);
		var parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length == 0) return ApplyIndices(new IdentifierExpr(name), indices);
		Expr expression                                   = new IdentifierExpr(parts[0]);
		for (var i = 1; i < parts.Length; ++i) expression = new MemberExpr(expression, parts[i]);
		return ApplyIndices(expression, indices);
	}

	private static Expr BuildDottedMember(Expr expression, string name, List<Expr> indices)
	{
		var parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length == 0) return ApplyIndices(new MemberExpr(expression, name), indices);
		foreach (var part in parts) expression = new MemberExpr(expression, part);
		return ApplyIndices(expression, indices);
	}

	private static Expr ApplyIndices(Expr expression, List<Expr> indices) =>
		indices.Count switch
		{
			0 => expression,
			1 => new ArrayIndexExpr(expression, indices[0]),
			_ => new MultiArrayIndexExpr(expression, indices),
		};

	private ArrayLiteralExpr BuildArrayLiteral(GS1Parser.Array_literalContext context)
	{
		if (context is not GS1Parser.ArrayLiteralContext arrayLiteral) throw Failure(context);
		List<Expr> values         = [];
		var        expectingValue = true;
		for (var i = 1; i < arrayLiteral.ChildCount - 1; ++i)
		{
			var child = arrayLiteral.GetChild(i);
			if (child is ITerminalNode terminal && terminal.Symbol.Type == GS1Parser.TOKEN_COMMA)
			{
				if (expectingValue) values.Add(new NumberExpr("0"));
				expectingValue = true;
			}
			else if (child is GS1Parser.ExpressionContext expression)
			{
				values.Add(BuildExpression(expression));
				expectingValue = false;
			}
		}

		return new(values);
	}

	private static Expr BuildLiteralLiteral(GS1Parser.Literal_literalContext context) => BuildLiteral(context.GetText());

	private static Expr BuildSpecialLiteral(GS1Parser.Special_literalContext context) =>
		context switch
		{
			GS1Parser.DirectionLiteralContext => DirectionExpr(context.GetText()),
			_                                 => new StringExpr(context.GetText()),
		};

	private Expr BuildCompoundString(GS1Parser.Compound_stringContext context) => BuildText(context);

	private Expr BuildText(IParseTree context)
	{
		if (context is GS1Parser.MessageCodeContext message) return BuildMessageCode(message);
		if (context is ITerminalNode token) return new StringExpr(token.GetText().Replace("\r", "").Replace("\n", ""));
		Expr result = new StringExpr("");
		for (var i = 0; i < context.ChildCount; i++)
		{
			var next = BuildText(context.GetChild(i));
			if (context.GetChild(i) is GS1Parser.MessageCodeContext && next is StringExpr literal && literal.Value.StartsWith('#'))
			{
				// Literal message codes keep the native hash/text boundary after interpolation.
				result = AppendText(result, new StringExpr("#"));
				var tail = literal.Value[1..];
				if (i + 1 < context.ChildCount && context.GetChild(i + 1) is ITerminalNode { Symbol.Type: GS1Parser.STRING } following)
				{
					tail += following.GetText().Replace("\r", "").Replace("\n", "");
					++i;
				}

				next = new StringExpr(tail);
			}

			if (result is not StringExpr && next is StringExpr text)
			{
				// Native interpolation retains each literal brace as a separate operand.
				var start = 0;
				for (var position = 0; position < text.Value.Length; ++position)
				{
					if (text.Value[position] is not ('{' or '}')) continue;
					result = AppendText(result, new StringExpr(text.Value[start..position]));
					result = AppendText(result, new StringExpr(text.Value[position].ToString()));
					start  = position + 1;
				}

				next = new StringExpr(text.Value[start..]);
			}

			result = AppendText(result, next);
		}

		return result;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private static Expr AppendText(Expr left, Expr right) =>
		(left, right) switch
		{
			(_, StringExpr { Value.Length: 0 }) => left,
			(StringExpr { Value.Length: 0 }, _) => right,
			(StringExpr a, StringExpr b)        => new StringExpr(a.Value + b.Value),
			_                                   => new BinaryExpr(left, "@", right),
		};

	private Expr BuildMessageCode(GS1Parser.MessageCodeContext context)
	{
		var  code      = context.MESSAGECODE().GetText();
		var  arguments = context.expression();
		Expr player    = arguments.Length == 1 ? new ArrayIndexExpr(new IdentifierExpr("players"), BuildExpression(arguments[0])) : new IdentifierExpr("player");
		var member = code switch
		{
			"#a" => "account",
			"#n" => "nick",
			"#c" => "chat",
			"#g" => "guild",
			"#m" => "ani",
			"#1" => "swordimg",
			"#2" => "shieldimg",
			"#3" => "headimg",
			"#5" => "horseimg",
			"#6" => "carrynpc",
			"#8" => "bodyimg",
			_    => null,
		};
		if (member != null) return new MemberExpr(player, member);
		if (code == "#f") return new IdentifierExpr("image") { IsGs1Embedded = true };
		if (code == "#D" && arguments.Length == 0) return new IdentifierExpr("downloadfile");
		if (code == "#N" && arguments.Length == 0) return new IdentifierExpr("name");
		if (code == "#N" && arguments.Length == 1) return new MemberExpr(new ArrayIndexExpr(new IdentifierExpr("npcs"), BuildExpression(arguments[0])), "name");
		if (code == "#F" && arguments.Length == 0) return new MemberExpr(new IdentifierExpr("level"), "name");
		if (code == "#L") return new MemberExpr(new MemberExpr(player, "level"), "name");
		if (code is "#w" or "#W")
		{
			Expr weapon = arguments.Length == 1 ? new ArrayIndexExpr(new MemberExpr(new IdentifierExpr("player"), "weapons"), BuildExpression(arguments[0])) : new MemberExpr(new IdentifierExpr("player"), "weapon");
			return new MemberExpr(weapon, code == "#W" ? "image" : "name");
		}

		if (code == "#s" && arguments.Length == 1) return new DynamicVarExpr(BuildText(arguments[0]));
		if (code == "#v" && arguments.Length == 1) return new CastExpr("float", BuildExpression(arguments[0]));
		if (code == "#p" && arguments.Length == 1) return new ArrayIndexExpr(new IdentifierExpr("params"), BuildExpression(arguments[0]));
		if (code == "#t" && arguments.Length == 1) return new ArrayIndexExpr(new IdentifierExpr("tokens"), BuildExpression(arguments[0]));
		if (code == "#I" && arguments.Length == 2) return new ArrayIndexExpr(new DynamicVarExpr(BuildText(arguments[0])), BuildExpression(arguments[1]));
		if (code == "#e" && arguments.Length == 3) return new MethodCallExpr(BuildExpression(arguments[2]), "substring", [BuildExpression(arguments[0]), BuildExpression(arguments[1])]) { IsGs1Embedded = true };
		if (code == "#T" && arguments.Length == 1) return new MethodCallExpr(TrimArgument(BuildExpression(arguments[0])), "trim", []) { IsGs1Embedded                                                    = true };
		if (code.StartsWith("#P", StringComparison.Ordinal) || code.StartsWith("#C", StringComparison.Ordinal))
		{
			var index = int.TryParse(code.AsSpan(2), out var value) ? new NumberExpr(value.ToString(CultureInfo.InvariantCulture)) : arguments.Length == 1 ? BuildExpression(arguments[0]) : null;
			if (index != null) return new ArrayIndexExpr(new MemberExpr(code.Length > 2 ? player : new IdentifierExpr("player"), code[1] == 'P' ? "attr" : "colors"), index);
		}

		return new StringExpr(context.GetText());
	}

	private static Expr BuildLiteral(string text) =>
		text switch
		{
			"true"                              => new BoolExpr(true),
			"false"                             => new BoolExpr(false),
			"allfeatures" or "allstats" or "pi" => new IdentifierExpr(text),
			_                                   => Number(text),
		};

	private static NumberExpr Number(string text)
	{
		if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			return new(Convert.ToInt32(text[2..], 16).ToString(CultureInfo.InvariantCulture));
		return new(text);
	}

	private static Expr DirectionExpr(string text) =>
		text switch
		{
			"up"    => new NumberExpr("0"),
			"left"  => new NumberExpr("1"),
			"down"  => new NumberExpr("2"),
			"right" => new NumberExpr("3"),
			_       => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? new NumberExpr((value % 4).ToString(CultureInfo.InvariantCulture)) : new StringExpr(text),
		};

	private Expr BuildBinaryChain<TContext>(ParserRuleContext context, TContext[] operands, Func<TContext, Expr> buildOperand) where TContext : ParserRuleContext
	{
		var expression = buildOperand(operands[0]);
		var operators  = OperatorTexts(context);
		for (var i = 1; i < operands.Length; ++i)
			expression = BuildNumericBinary(expression, NormalizeOperator(operators[i - 1]), buildOperand(operands[i]));
		return expression;
	}

	private Expr BuildBinaryChildren(ParserRuleContext context, Func<IParseTree, Expr?> buildOperand)
	{
		Expr?   expression = null;
		string? op         = null;
		for (var i = 0; i < context.ChildCount; ++i)
		{
			var child = context.GetChild(i);
			if (child is ITerminalNode terminal && IsBinaryOperator(terminal.Symbol.Type))
			{
				op = NormalizeOperator(terminal.GetText());
				continue;
			}

			var operand = buildOperand(child);
			if (operand == null) continue;
			if (expression == null) expression = operand;
			else expression                    = BuildNumericBinary(expression, op ?? throw Failure(context), operand);
			op = null;
		}

		return expression ?? throw Failure(context);
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private static bool? ConstantTruth(Expr expression) =>
		expression switch
		{
			BoolExpr boolean                                                                                                     => boolean.Value,
			NumberExpr number when double.TryParse(number.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) => value != 0,
			_                                                                                                                    => null,
		};

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private Expr BuildNumericBinary(Expr left, string op, Expr right)
	{
		if (op is "||" or "&&")
		{
			left  = AsBooleanOperand(left);
			right = AsBooleanOperand(right);
		}

		if (_foldConditions && op is "||" or "&&")
		{
			var truth = ConstantTruth(left);
			if (truth == true && op == "||" || truth == false && op == "&&") return new BoolExpr(truth.Value);
		}

		var x = left is IdentifierExpr { Name: "pi" }  ? Math.PI : left is NumberExpr a && double.TryParse(a.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var leftValue)   ? leftValue : double.NaN;
		var y = right is IdentifierExpr { Name: "pi" } ? Math.PI : right is NumberExpr b && double.TryParse(b.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var rightValue) ? rightValue : double.NaN;
		if (double.IsFinite(x) && double.IsFinite(y))
		{
			var value = op switch
			{
				"+"             => x + y,
				"-"             => x - y,
				"*"             => x * y,
				"/" when y != 0 => x / y,
				"%" when y != 0 => x % y,
				"^"             => Math.Pow(x, y),
				_               => double.NaN,
			};
			if (double.IsFinite(value)) return new NumberExpr(value.ToString("G", CultureInfo.InvariantCulture));
		}

		return new BinaryExpr(left, op, right);
	}

	private static List<string> OperatorTexts(ParserRuleContext context)
	{
		List<string> operators = [];
		for (var i = 0; i < context.ChildCount; ++i)
			if (context.GetChild(i) is ITerminalNode terminal && IsBinaryOperator(terminal.Symbol.Type))
				operators.Add(terminal.Symbol.Type == GS1Parser.OP_ASSIGN ? "==" : NormalizeOperator(terminal.GetText()));
		return operators;
	}

	private static bool IsBinaryOperator(int type) =>
		type is GS1Parser.OP_LOGICALOR or GS1Parser.OP_LOGICALAND or GS1Parser.OP_EQUAL or GS1Parser.OP_ASSIGN or GS1Parser.OP_NOTEQ or GS1Parser.OP_LESS or GS1Parser.OP_GREAT or GS1Parser.OP_LESS_EQ or GS1Parser.OP_GREAT_EQ
			or GS1Parser.OP_ADD or GS1Parser.OP_SUB or GS1Parser.OP_MUL or GS1Parser.OP_DIV or GS1Parser.OP_MOD or GS1Parser.OP_POW;
}