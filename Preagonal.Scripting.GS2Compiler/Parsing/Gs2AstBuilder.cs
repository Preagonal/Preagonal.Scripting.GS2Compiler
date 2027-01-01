using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Parsing.ParserHelpers;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal sealed class Gs2AstBuilder
{
	private readonly Dictionary<string, Expr>                    _constants = new(StringComparer.Ordinal);
	private readonly Dictionary<string, Dictionary<string, int>> _enums     = new(StringComparer.Ordinal);
	private          bool                                        _comparisonContext;
	private          int                                         _lambdaId = 1;

	public ProgramNode Build(IEnumerable<GS2Parser.DeclarationContext> declarations)
	{
		List<ProgramItem> items         = [];
		var               gs1EventFlags = 0;
		foreach (var declaration in declarations)
		{
			if (declaration.constDeclaration() is { } constDeclaration) BuildConst(constDeclaration);
			else if (declaration.enumDeclaration() is { } enumDeclaration) BuildEnum(enumDeclaration);
			else if (declaration.functionDeclaration() is { } functionDeclaration) items.Add(new FunctionItem(BuildFunction(functionDeclaration)));
			else if (declaration.statement() is { } statement)
			{
				var builtStatement = BuildStatement(statement);
				gs1EventFlags |= Gs1EventFlagScanner.Scan(builtStatement);
				items.Add(new StatementItem(builtStatement));
			}
		}

		return new(_constants, _enums, items, gs1EventFlags);
	}

	private void BuildConst(GS2Parser.ConstDeclarationContext context) => _constants[context.IDENTIFIER().GetText()] = BuildExpression(context.expression());

	private void BuildEnum(GS2Parser.EnumDeclarationContext context)
	{
		var                     enumName = context.IDENTIFIER().GetText();
		Dictionary<string, int> values   = new(StringComparer.Ordinal);
		var                     index    = 0;
		foreach (var member in context.enumMember())
		{
			if (member.expression() != null) index = ParseEnumValue(member.expression());
			values[member.IDENTIFIER().GetText()] = index++;
		}

		_enums[enumName] = values;
	}

	private int ParseEnumValue(GS2Parser.ExpressionContext context) =>
		BuildExpression(context) switch
		{
			NumberExpr number                                    => int.Parse(number.Text, CultureInfo.InvariantCulture),
			UnaryExpr { Op: "-", Expression: NumberExpr number } => -int.Parse(number.Text, CultureInfo.InvariantCulture),
			_                                                    => 0,
		};

	private FunctionNode BuildFunction(GS2Parser.FunctionDeclarationContext context)
	{
		var (name, objectName) = SplitFunctionName(context.functionName().GetText());
		return new(name, objectName, context.PUBLIC() != null, BuildArguments(context.parameterList()?.argumentList()), BuildFunctionBody(context.statement()));
	}

	private List<Stmt> BuildStatementBody(GS2Parser.StatementContext? context)
	{
		if (context == null) return [];
		if (context.block() is { } block) return BuildBlock(block);
		if (IsEmptyStatement(context)) return [];
		return [new InlineStmt(BuildStatement(context))];
	}

	private List<Stmt> BuildFunctionBody(GS2Parser.StatementContext? context)
	{
		if (context == null) return [];
		if (context.block() is { } block) return BuildBlock(block);
		if (IsEmptyStatement(context)) return [];
		return [BuildStatement(context)];
	}

	private List<Stmt> BuildBlock(GS2Parser.BlockContext context)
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

	private Stmt BuildStatement(GS2Parser.StatementContext context)
	{
		if (IsEmptyStatement(context)) return new BlockStmt([]);
		if (context.block() is { } block) return new BlockStmt(BuildBlock(block));
		if (context.ifStatement() is { } ifStatement) return BuildIf(ifStatement);
		if (context.forStatement() is { } forStatement) return BuildFor(forStatement);
		if (context.whileStatement() is { } whileStatement) return new WhileStmt(BuildCondition(whileStatement.expression()), BuildStatementBody(whileStatement.statement()));
		if (context.switchStatement() is { } switchStatement) return BuildSwitch(switchStatement);
		if (context.withStatement() is { } withStatement) return new WithStmt(BuildExpression(withStatement.expression()), BuildStatementBody(withStatement.statement()));
		if (context.newStatement() is { } newStatement) return new NewStmt(newStatement.IDENTIFIER().GetText(), BuildArguments(newStatement.argumentList()), newStatement.block() == null ? [] : BuildBlock(newStatement.block()));
		if (context.returnStatement() is { } returnStatement) return new ReturnStmt(returnStatement.expression() == null ? new NumberExpr("0") : BuildExpression(returnStatement.expression()));
		if (context.breakStatement() is { } breakStatement) return new BreakStmt { Label          = breakStatement.IDENTIFIER()?.GetText() };
		if (context.continueStatement() is { } continueStatement) return new ContinueStmt { Label = continueStatement.IDENTIFIER()?.GetText() };
		if (context.gotoStatement() is { } gotoStatement) return new GotoStmt(gotoStatement.IDENTIFIER().GetText());
		if (context.labelStatement() is { } labelStatement)
		{
			var label = labelStatement.IDENTIFIER().GetText();
			if (labelStatement.statement() is not { } target) return new LabelStmt(label);
			var statement = BuildStatement(target);
			statement = statement switch
			{
				ForStmt loop     => loop with { Label = label },
				ForEachStmt loop => loop with { Label = label },
				WhileStmt loop   => loop with { Label = label },
				_                => statement,
			};
			return new BlockStmt([new LabelStmt(label), statement]);
		}

		if (context.expressionStatement() is { } expressionStatement)
		{
			var expression = BuildExpression(expressionStatement.expression());
			return expression switch
			{
				IdentifierExpr { Name: "destroy" or "hide" or "show" or "enableweapons" } command => new ExprStmt(new CallExpr(command.Name, [])),
				IdentifierExpr or MemberExpr { Object: IdentifierExpr }                           => new BlockStmt([]),
				_                                                                                 => new ExprStmt(expression),
			};
		}

		throw Failure(context);
	}

	private static bool IsEmptyStatement(GS2Parser.StatementContext context) => context.SEMI() != null && context.ChildCount == 1;

	private IfStmt BuildIf(GS2Parser.IfStatementContext context)
	{
		var        hasElse  = context.ELSE() != null || context.ELSEIF() != null;
		List<Stmt> elseBody = [];
		if (context.ELSE() != null) elseBody        = BuildStatementBody(context.statement(1));
		else if (context.ifTail() != null) elseBody = [BuildIfTail(context.ifTail())];
		return new(BuildCondition(context.expression()), BuildStatementBody(context.statement(0)), elseBody, hasElse);
	}

	private IfStmt BuildIfTail(GS2Parser.IfTailContext context)
	{
		var        hasElse  = context.ELSE() != null || context.ELSEIF() != null;
		List<Stmt> elseBody = [];
		if (context.ELSE() != null) elseBody        = BuildStatementBody(context.statement(1));
		else if (context.ifTail() != null) elseBody = [BuildIfTail(context.ifTail())];
		return new(BuildCondition(context.expression()), BuildStatementBody(context.statement(0)), elseBody, hasElse);
	}

	private Stmt BuildFor(GS2Parser.ForStatementContext context)
	{
		var expressions = context.expression();
		if (context.COLON() != null) return new ForEachStmt(BuildExpression(expressions[0]), BuildExpression(expressions[1]), BuildStatementBody(context.statement()));
		Expr? init = null;
		Expr? post = null;
		var   expressionIndex = 0;
		if (expressions.Length > expressionIndex && expressions[expressionIndex].Start.TokenIndex < context.SEMI(0).Symbol.TokenIndex) init = BuildExpression(expressions[expressionIndex++]);
		var condition = expressions.Length > expressionIndex && expressions[expressionIndex].Start.TokenIndex < context.SEMI(1).Symbol.TokenIndex ? BuildExpression(expressions[expressionIndex++]) : new BoolExpr(true);
		if (expressions.Length > expressionIndex) post = BuildExpression(expressions[expressionIndex]);
		return new ForStmt(init, condition, post, BuildStatementBody(context.statement()));
	}

	private SwitchStmt BuildSwitch(GS2Parser.SwitchStatementContext context)
	{
		List<SwitchCase> cases  = [];
		List<Expr?>      labels = [];
		foreach (var switchCase in context.switchCase())
		{
			labels.Add(switchCase.DEFAULT() != null ? null : BuildExpression(switchCase.expression()));
			var statements = switchCase.statement().Select(BuildStatement).ToList();
			if (statements.Count == 0) continue;
			cases.Add(new([.. labels], statements));
			labels.Clear();
		}

		if (labels.Count > 0)
		{
			cases.Add(new([.. labels], []));
		}

		return new(BuildExpression(context.expression()), cases);
	}

	private Expr BuildExpression(GS2Parser.ExpressionContext context) => BuildAssignment(context.assignmentExpression());

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private Expr BuildCondition(GS2Parser.ExpressionContext context)
	{
		var comparisonContext = _comparisonContext;
		_comparisonContext = true;
		try
		{
			return BuildExpression(context);
		}
		finally
		{
			_comparisonContext = comparisonContext;
		}
	}

	private Expr BuildAssignment(GS2Parser.AssignmentExpressionContext context)
	{
		var left = BuildConditional(context.conditionalExpression());
		if (context.assignmentOperator() == null) return left;
		var comparisonContext = _comparisonContext;
		var op                = NormalizeOperator(context.assignmentOperator().GetText());
		_comparisonContext = false;
		try
		{
			return new BinaryExpr(left, comparisonContext && op == "=" ? "==" : op, BuildAssignment(context.assignmentExpression()));
		}
		finally
		{
			_comparisonContext = comparisonContext;
		}
	}

	private Expr BuildConditional(GS2Parser.ConditionalExpressionContext context)
	{
		var condition = BuildLogicalOr(context.logicalOrExpression());
		return context.QUESTION() == null ? condition : new TernaryExpr(condition, BuildExpression(context.expression()), BuildConditional(context.conditionalExpression()));
	}

	// A single operand needs no temporary operand array, operator list or delegate.
	private Expr BuildLogicalOr(GS2Parser.LogicalOrExpressionContext context)   => context.ChildCount == 1 ? BuildLogicalAnd(context.logicalAndExpression(0)) : BuildBinaryChain(context, context.logicalAndExpression(), BuildLogicalAnd);
	private Expr BuildLogicalAnd(GS2Parser.LogicalAndExpressionContext context) => context.ChildCount == 1 ? BuildBitwise(context.bitwiseExpression(0)) : BuildBinaryChain(context, context.bitwiseExpression(), BuildBitwise);
	private Expr BuildBitwise(GS2Parser.BitwiseExpressionContext context)       => context.ChildCount == 1 ? BuildEquality(context.equalityExpression(0)) : BuildBinaryChain(context, context.equalityExpression(), BuildEquality);

	private Expr BuildEquality(GS2Parser.EqualityExpressionContext context)
	{
		if (context.ChildCount == 1) return BuildComparison(context.comparisonExpression(0));
		var comparisons     = context.comparisonExpression();
		var ranges          = context.rangeExpression();
		var comparisonIndex = 1;
		var rangeIndex      = 0;
		var expression      = BuildComparison(comparisons[0]);
		for (var i = 1; i < context.ChildCount; ++i)
		{
			if (context.GetChild(i) is not ITerminalNode terminal) continue;
			if (terminal.Symbol.Type == GS2Parser.IN) expression = BuildInRange(expression, ranges[rangeIndex++]);
			else expression                                      = new BinaryExpr(expression, NormalizeOperator(terminal.GetText()), BuildComparison(comparisons[comparisonIndex++]));
		}

		return expression;
	}

	private Expr BuildInRange(Expr left, GS2Parser.RangeExpressionContext context)
	{
		if (context.comparisonExpression() != null) return new InExpr(left, BuildComparison(context.comparisonExpression()), null);
		var expressions = context.expression();
		return new InExpr(left, BuildExpression(expressions[0]), expressions.Length > 1 ? BuildExpression(expressions[1]) : null);
	}

	private Expr BuildComparison(GS2Parser.ComparisonExpressionContext context)         => context.ChildCount == 1 ? BuildConcat(context.concatExpression(0)) : BuildBinaryChain(context, context.concatExpression(), BuildConcat);
	private Expr BuildConcat(GS2Parser.ConcatExpressionContext context)                 => context.ChildCount == 1 ? BuildAdditive(context.additiveExpression(0)) : BuildBinaryChain(context, context.additiveExpression(), BuildAdditive);
	private Expr BuildAdditive(GS2Parser.AdditiveExpressionContext context)             => context.ChildCount == 1 ? BuildMultiplicative(context.multiplicativeExpression(0)) : BuildBinaryChain(context, context.multiplicativeExpression(), BuildMultiplicative);
	private Expr BuildMultiplicative(GS2Parser.MultiplicativeExpressionContext context) => context.ChildCount == 1 ? BuildPrefix(context.prefixExpression(0)) : BuildBinaryChain(context, context.prefixExpression(), BuildPrefix);

	private Expr BuildPrefix(GS2Parser.PrefixExpressionContext context)
	{
		if (context.postfixExpression() != null) return BuildPostfix(context.postfixExpression());
		var op         = context.op.Text;
		var expression = BuildPrefix(context.prefixExpression());
		return op switch
		{
			"@"                                     => new StringCastExpr(expression),
			"!" when expression is BoolExpr boolean => new BoolExpr(!boolean.Value),
			_                                       => new UnaryExpr(op, expression),
		};
	}

	private Expr BuildPostfix(GS2Parser.PostfixExpressionContext context)
	{
		var expression = BuildPrimary(context.primaryExpression());
		if (context.ChildCount == 1) return expression;
		foreach (var part in context.postfixPart())
		{
			if (part.DOT() != null && part.IDENTIFIER() != null)
			{
				var name = part.IDENTIFIER().GetText();
				expression = expression is IdentifierExpr identifier && _enums.TryGetValue(identifier.Name, out var members) && members.TryGetValue(name, out var value)
					? new NumberExpr(value.ToString(CultureInfo.InvariantCulture))
					: new MemberExpr(expression, name);
				continue;
			}

			if (part.DOT() != null && part.expression() != null)
			{
				expression = new DynamicMemberExpr(expression, BuildDynamicMemberName(part.expression()));
				continue;
			}

			if (part.LBRACK() != null)
			{
				expression = ApplyIndices(expression, BuildArguments(part.argumentList()), true);
				continue;
			}

			if (part.op != null)
			{
				expression = new UnaryExpr(part.op.Text, expression, true);
				continue;
			}

			if (expression is IdentifierExpr { Name: "imgwidth" or "imgheight" } legacyImageCall)
			{
				var interval = new Antlr4.Runtime.Misc.Interval(part.LPAREN().Symbol.StopIndex + 1, part.RPAREN().Symbol.StartIndex - 1);
				var argument = part.Start.InputStream.GetText(interval).TrimStart();
				expression = new CallExpr("get" + legacyImageCall.Name, [new StringExpr(argument)]);
				continue;
			}

			var args = BuildArguments(part.argumentList());
			if (expression is IdentifierExpr { Name: "sarraylen" } && part.argumentList() is { } stringArguments)
				args = [.. stringArguments.expression().Select(argument => (Expr)new StringExpr(argument.GetText()))];
			expression = expression switch
			{
				IdentifierExpr id        => new CallExpr(id.Name, args),
				MemberExpr member        => new MethodCallExpr(member.Object, member.Name, args),
				DynamicMemberExpr member => new DynamicMethodCallExpr(member.Object, member.Name, args),
				CallExpr call            => new ChainedCallExpr(call, args),
				_                        => expression,
			};
		}

		return expression;
	}

	private Expr BuildDynamicMemberName(GS2Parser.ExpressionContext context)
	{
		var expression = BuildExpression(context);
		return context.Start.Type == GS2Parser.CONCAT ? new StringCastExpr(RemoveLeadingStringCast(expression)) : expression;
	}

	private static Expr RemoveLeadingStringCast(Expr expression) =>
		expression switch
		{
			StringCastExpr cast                                         => cast.Expression,
			BinaryExpr { Left: var left, Op: var op, Right: var right } => new BinaryExpr(RemoveLeadingStringCast(left), op, right),
			_                                                           => expression,
		};

	private Expr BuildPrimary(GS2Parser.PrimaryExpressionContext context)
	{
		if (context.NUMBER() != null) return new NumberExpr(context.NUMBER().GetText());
		if (context.STRING() != null)
		{
			var text = context.STRING().GetText();
			if (text == "\\") throw Failure(context);
			return new StringExpr(text);
		}

		if (context.TRUE() != null) return new BoolExpr(true);
		if (context.FALSE() != null) return new BoolExpr(false);
		if (context.NULL() != null) return new NullExpr();
		if (context.castExpression() != null) return BuildCast(context.castExpression());
		if (context.IDENTIFIER() != null) return BuildIdentifier(context.IDENTIFIER().GetText());
		if (context.arrayLiteral() != null) return new ArrayLiteralExpr(BuildArguments(context.arrayLiteral().argumentList()));
		if (context.lambdaExpression() != null) return BuildLambda(context.lambdaExpression());
		if (context.newExpression() != null) return BuildNewExpression(context.newExpression());
		if (context.expression() != null) return BuildExpression(context.expression());
		throw Failure(context);
	}

	private static Expr BuildIdentifier(string text)
	{
		var keyCode = text switch { "VK_LEFT" => "37", "VK_UP" => "38", "VK_RIGHT" => "39", "VK_DOWN" => "40", "VK_DELETE" => "46", _ => null };
		if (keyCode != null) return new NumberExpr(keyCode);
		if (text is "playerx" or "playery" or "playerz" or "playerdir" or "playerreading") return new MemberExpr(new IdentifierExpr("player"), text[6..]);
		if (!text.Contains("::", StringComparison.Ordinal)) return new IdentifierExpr(text);
		var parts = text.Split("::", StringSplitOptions.None);
		return parts.Length == 2 && !parts[0].StartsWith('$') ? new EnumExpr(parts[0], parts[1]) : new IdentifierExpr(text);
	}

	private CastExpr BuildCast(GS2Parser.CastExpressionContext context)
	{
		var type = context.INT_CAST() != null ? "int" : context.FLOAT_CAST() != null ? "float" : "_";
		return new(type, BuildExpression(context.expression()));
	}

	private LambdaExpr BuildLambda(GS2Parser.LambdaExpressionContext context) => new($"function_100_{_lambdaId++}", BuildArguments(context.argumentList()), BuildStatementBody(context.statement()));

	private Expr BuildNewExpression(GS2Parser.NewExpressionContext context) =>
		context.IDENTIFIER() != null ? new NewObjectExpr(context.IDENTIFIER().GetText(), BuildArguments(context.argumentList())) : new NewArrayExpr([.. context.arrayRank().Select(rank => BuildExpression(rank.expression()))]);

	private static Expr ApplyIndices(Expr expression, List<Expr> indices, bool zeroWhenEmpty) =>
		indices.Count switch
		{
			0 => zeroWhenEmpty ? new ArrayIndexExpr(expression, new NumberExpr("0")) : expression,
			1 => new ArrayIndexExpr(expression, indices[0]),
			_ => new MultiArrayIndexExpr(expression, indices),
		};

	private List<Expr> BuildArguments(GS2Parser.ArgumentListContext? context) => context == null ? [] : [.. context.expression().Select(BuildExpression)];

	private static Expr BuildBinaryChain<TContext>(ParserRuleContext context, TContext[] operands, Func<TContext, Expr> buildOperand) where TContext : ParserRuleContext
	{
		var expression = buildOperand(operands[0]);
		var operators  = OperatorTexts(context);
		for (var i = 1; i < operands.Length; ++i)
		{
			var op    = NormalizeOperator(operators[i - 1]);
			var right = buildOperand(operands[i]);
			if (expression is BoolExpr boolean && (op == "||" && boolean.Value || op == "&&" && !boolean.Value)) continue;
			if (op == "@" && expression is StringExpr leftString && right is StringExpr rightString)
				expression = new StringExpr(leftString.Value + rightString.Value);
			else
			{
				var x = expression is IdentifierExpr { Name: "pi" } ? Math.PI : expression is NumberExpr leftNumber ? double.Parse(leftNumber.Text, CultureInfo.InvariantCulture) : double.NaN;
				var y = right is IdentifierExpr { Name: "pi" }      ? Math.PI : right is NumberExpr rightNumber     ? double.Parse(rightNumber.Text, CultureInfo.InvariantCulture) : double.NaN;
				var value = op switch
				{
					"+"             => x + y,
					"-"             => x - y,
					"*"             => x * y,
					"/" when y != 0 => x / y,
					"%" when y != 0 => x % y,
					"^"             => Math.Pow(x, y),
					"&"             => (int)x & (int)y,
					"|"             => (int)x | (int)y,
					"xor"           => (int)x ^ (int)y,
					"<<"            => (int)x << (int)y,
					">>"            => (int)x >> (int)y,
					_               => double.NaN,
				};
				expression = double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(value) ? new NumberExpr(value.ToString("G", CultureInfo.InvariantCulture)) : new BinaryExpr(expression, op, right);
			}
		}

		return expression;
	}

	private static List<string> OperatorTexts(ParserRuleContext context)
	{
		List<string> operators = [];
		for (var i = 0; i < context.ChildCount; ++i)
			if (context.GetChild(i) is ITerminalNode terminal && IsBinaryOperator(terminal.Symbol.Type))
				operators.Add(terminal.GetText());
		return operators;
	}

	private static bool IsBinaryOperator(int type) =>
		type is GS2Parser.OR or GS2Parser.AND or GS2Parser.BAND or GS2Parser.BOR or GS2Parser.BXOR or GS2Parser.SHL or GS2Parser.SHR or GS2Parser.EQ or GS2Parser.NEQ or GS2Parser.NEQ_ALT or GS2Parser.LT or GS2Parser.LTE or GS2Parser.LTE_ALT
			or GS2Parser.GT or GS2Parser.GTE or GS2Parser.GTE_ALT or GS2Parser.CONCAT or GS2Parser.PLUS or GS2Parser.MINUS or GS2Parser.MUL or GS2Parser.DIV or GS2Parser.MOD or GS2Parser.POW;
}