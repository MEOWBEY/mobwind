using ICSharpCode.Decompiler.CSharp.Syntax;
using Rewind.Output;

int passed = 0;

string Apply(SyntaxTree tree)
{
    UnityCompatFixes.Apply(tree);
    return tree.ToString().Replace(" (", "(").Replace(" [", "[");
}

void Assert(bool condition, string name, string detail = "")
{
    if (!condition)
        throw new InvalidOperationException($"FAIL: {name}" + (detail.Length > 0 ? $"\n{detail}" : ""));
    Console.WriteLine($"PASS: {name}");
    passed++;
}

AstType ListOf(string elem) => new SimpleType("List", new PrimitiveType(elem));

// 1. Math.PI and Math.E rewrite to exact double literals.
{
    var tree = new SyntaxTree();
    var cls = new TypeDeclaration { Name = "T" };
    cls.Members.Add(new MethodDeclaration
    {
        Name = "Area",
        ReturnType = new PrimitiveType("double"),
        Body = new BlockStatement
        {
            new ReturnStatement(
                new BinaryOperatorExpression(
                    new MemberReferenceExpression(new IdentifierExpression("Math"), "PI"),
                    BinaryOperatorType.Multiply,
                    new MemberReferenceExpression(
                        new TypeReferenceExpression(new MemberType(new SimpleType("System"), "Math")),
                        "E")))
        }
    });
    tree.Members.Add(cls);
    string output = Apply(tree);
    Assert(!output.Contains("Math.PI", StringComparison.Ordinal), "Math.PI rewritten", output);
    Assert(!output.Contains("Math.E", StringComparison.Ordinal), "Math.E rewritten", output);
    Assert(output.Contains("3.14159265358979", StringComparison.Ordinal), "Math.PI exact literal", output);
    Assert(output.Contains("2.71828182845904", StringComparison.Ordinal), "Math.E exact literal", output);
}

// 2. Chained inlined List<float>.Add (Vibro.cs shape) collapses cleanly.
{
    var tree = new SyntaxTree();
    var cls = new TypeDeclaration { Name = "Vibro" };
    var body = new BlockStatement();
    body.Add(new VariableDeclarationStatement(ListOf("float"), "list", new ObjectCreateExpression(ListOf("float"))));
    body.Add(new VariableDeclarationStatement(new PrimitiveType("int"), "version", new MemberReferenceExpression(new IdentifierExpression("list"), "_version")));
    body.Add(new VariableDeclarationStatement(new PrimitiveType("float").MakeArrayType(), "items", new MemberReferenceExpression(new IdentifierExpression("list"), "_items")));
    body.Add(new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IdentifierExpression("list"), "_version"), new BinaryOperatorExpression(new IdentifierExpression("version"), BinaryOperatorType.Add, new PrimitiveExpression(1)))));
    body.Add(new VariableDeclarationStatement(new PrimitiveType("int"), "count", new MemberReferenceExpression(new IdentifierExpression("list"), "Count")));
    body.Add(new VariableDeclarationStatement(new PrimitiveType("long"), "num", new IdentifierExpression("count")));
    body.Add(new IfElseStatement(
        new BinaryOperatorExpression(
            new CastExpression(new PrimitiveType("uint"), new MemberReferenceExpression(new IdentifierExpression("items"), "Length")),
            BinaryOperatorType.GreaterThan,
            new CastExpression(new PrimitiveType("uint"), new IdentifierExpression("count"))),
        new BlockStatement
        {
            new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IdentifierExpression("list"), "_size"), new BinaryOperatorExpression(new IdentifierExpression("count"), BinaryOperatorType.Add, new PrimitiveExpression(1)))),
            new ExpressionStatement(new AssignmentExpression(new IndexerExpression(new IdentifierExpression("items"), new IdentifierExpression("num")), new PrimitiveExpression(0f))),
            new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IdentifierExpression("list"), "_version"), new BinaryOperatorExpression(new IdentifierExpression("version"), BinaryOperatorType.Add, new PrimitiveExpression(2)))),
        },
        new BlockStatement
        {
            new ExpressionStatement(new InvocationExpression(new MemberReferenceExpression(new IdentifierExpression("list"), "AddWithResize"), new PrimitiveExpression(0f))),
        }));
    cls.Members.Add(new MethodDeclaration { Name = "Init", ReturnType = new PrimitiveType("void"), Body = body });
    tree.Members.Add(cls);
    string output = Apply(tree);
    Assert(output.Contains("list.Add(0f);", StringComparison.Ordinal), "Vibro Add folded", output);
    Assert(!output.Contains("_items", StringComparison.Ordinal), "Vibro _items removed", output);
    Assert(!output.Contains("_version", StringComparison.Ordinal), "Vibro _version removed", output);
    Assert(!output.Contains("_size", StringComparison.Ordinal), "Vibro _size removed", output);
    Assert(!output.Contains("AddWithResize", StringComparison.Ordinal), "Vibro AddWithResize removed", output);
}

// 3. Guarded `if (!(items != null)) throw;`, continuation alias `list2 = list;`, and post-add count `num6 = list.Count;` (DiggRing/TaskMan shape).
{
    var tree = new SyntaxTree();
    var cls = new TypeDeclaration { Name = "DiggRing" };
    var body = new BlockStatement();
    body.Add(new VariableDeclarationStatement(ListOf("int"), "list", new IdentifierExpression("indices")));
    body.Add(new VariableDeclarationStatement(new PrimitiveType("int").MakeArrayType(), "items", new MemberReferenceExpression(new IdentifierExpression("list"), "_items")));
    body.Add(new ExpressionStatement(new UnaryOperatorExpression(UnaryOperatorType.PostIncrement, new MemberReferenceExpression(new IdentifierExpression("list"), "_version"))));
    body.Add(new IfElseStatement(
        new UnaryOperatorExpression(UnaryOperatorType.Not, new ParenthesizedExpression(new BinaryOperatorExpression(new IdentifierExpression("items"), BinaryOperatorType.InEquality, new NullReferenceExpression()))),
        new BlockStatement { new ThrowStatement(new ObjectCreateExpression(new SimpleType("NullReferenceException"))) }));
    body.Add(new VariableDeclarationStatement(new PrimitiveType("int"), "count", new MemberReferenceExpression(new IdentifierExpression("list"), "Count")));
    body.Add(new VariableDeclarationStatement(ListOf("int"), "list2"));
    body.Add(new VariableDeclarationStatement(new PrimitiveType("int"), "num6"));
    body.Add(new IfElseStatement(
        new BinaryOperatorExpression(
            new CastExpression(new PrimitiveType("uint"), new MemberReferenceExpression(new IdentifierExpression("items"), "Length")),
            BinaryOperatorType.GreaterThan,
            new CastExpression(new PrimitiveType("uint"), new IdentifierExpression("count"))),
        new BlockStatement
        {
            new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IdentifierExpression("list"), "_size"), new BinaryOperatorExpression(new IdentifierExpression("count"), BinaryOperatorType.Add, new PrimitiveExpression(1)))),
            new ExpressionStatement(new AssignmentExpression(new IndexerExpression(new IdentifierExpression("items"), new IdentifierExpression("count")), new IdentifierExpression("num"))),
            new ExpressionStatement(new AssignmentExpression(new IdentifierExpression("list2"), new IdentifierExpression("list"))),
            new ExpressionStatement(new AssignmentExpression(new IdentifierExpression("num6"), new BinaryOperatorExpression(new IdentifierExpression("count"), BinaryOperatorType.Add, new PrimitiveExpression(1)))),
        },
        new BlockStatement
        {
            new ExpressionStatement(new InvocationExpression(new MemberReferenceExpression(new IdentifierExpression("list"), "AddWithResize"), new IdentifierExpression("num"))),
            new ExpressionStatement(new AssignmentExpression(new IdentifierExpression("list2"), new IdentifierExpression("list"))),
            new ExpressionStatement(new AssignmentExpression(new IdentifierExpression("num6"), new MemberReferenceExpression(new IdentifierExpression("list"), "Count"))),
        }));
    body.Add(new ExpressionStatement(new InvocationExpression(new MemberReferenceExpression(new IdentifierExpression("list2"), "Add"), new IdentifierExpression("num6"))));
    cls.Members.Add(new MethodDeclaration { Name = "Build", ReturnType = new PrimitiveType("void"), Body = body });
    tree.Members.Add(cls);
    string output = Apply(tree);
    Assert(output.Contains("list.Add(num);", StringComparison.Ordinal), "DiggRing Add folded", output);
    Assert(output.Contains("list2 = list;", StringComparison.Ordinal), "Continuation alias preserved", output);
    Assert(output.Contains("num6 = list.Count;", StringComparison.Ordinal), "Post-add count alias preserved", output);
    Assert(!output.Contains("_items", StringComparison.Ordinal), "Dead items exit guard removed", output);
    Assert(!output.Contains("_version", StringComparison.Ordinal), "Dead _version removed", output);
}

// 4. Negative case: unrelated if/else with Length is untouched.
{
    var tree = new SyntaxTree();
    var cls = new TypeDeclaration { Name = "Neg" };
    cls.Members.Add(new MethodDeclaration
    {
        Name = "Foo",
        ReturnType = new PrimitiveType("void"),
        Body = new BlockStatement
        {
            new IfElseStatement(
                new BinaryOperatorExpression(new MemberReferenceExpression(new IdentifierExpression("a"), "Length"), BinaryOperatorType.GreaterThan, new IdentifierExpression("i")),
                new BlockStatement { new ExpressionStatement(new AssignmentExpression(new IndexerExpression(new IdentifierExpression("a"), new IdentifierExpression("i")), new IdentifierExpression("v"))) },
                new BlockStatement { new ExpressionStatement(new InvocationExpression(new IdentifierExpression("Log"), new IdentifierExpression("v"))) })
        }
    });
    tree.Members.Add(cls);
    string output = Apply(tree);
    Assert(output.Contains("a[i] = v;", StringComparison.Ordinal) && output.Contains("Log(v);", StringComparison.Ordinal), "Negative case untouched", output);
}

// 5. Struct-element List<FBLaterEvent>.Add(item) (FireBaseMan.cs shape) preserves setup stores.
{
    var tree = new SyntaxTree();
    var cls = new TypeDeclaration { Name = "FireBaseMan" };
    var body = new BlockStatement();
    body.Add(new VariableDeclarationStatement(new SimpleType("FBLaterEvent"), "item"));
    body.Add(new VariableDeclarationStatement(new SimpleType("List", new SimpleType("FBLaterEvent")), "laterEvents2", new IdentifierExpression("_laterEvents")));
    body.Add(new VariableDeclarationStatement(new SimpleType("FBLaterEvent").MakeArrayType(), "items", new MemberReferenceExpression(new IdentifierExpression("laterEvents2"), "_items")));
    body.Add(new ExpressionStatement(new UnaryOperatorExpression(UnaryOperatorType.PostIncrement, new MemberReferenceExpression(new IdentifierExpression("laterEvents2"), "_version"))));
    body.Add(new VariableDeclarationStatement(new PrimitiveType("int"), "count", new MemberReferenceExpression(new IdentifierExpression("laterEvents2"), "Count")));
    body.Add(new IfElseStatement(
        new BinaryOperatorExpression(
            new CastExpression(new PrimitiveType("uint"), new MemberReferenceExpression(new IdentifierExpression("items"), "Length")),
            BinaryOperatorType.GreaterThan,
            new CastExpression(new PrimitiveType("uint"), new IdentifierExpression("count"))),
        new BlockStatement
        {
            new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IdentifierExpression("laterEvents2"), "_size"), new BinaryOperatorExpression(new IdentifierExpression("count"), BinaryOperatorType.Add, new PrimitiveExpression(1)))),
            new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IndexerExpression(new IdentifierExpression("items"), new IdentifierExpression("count")), "name"), new IdentifierExpression("name"))),
            new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IndexerExpression(new IdentifierExpression("items"), new IdentifierExpression("count")), "parameters"), new IdentifierExpression("parameters"))),
        },
        new BlockStatement
        {
            new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IdentifierExpression("item"), "name"), new IdentifierExpression("name"))),
            new ExpressionStatement(new AssignmentExpression(new MemberReferenceExpression(new IdentifierExpression("item"), "parameters"), new IdentifierExpression("parameters"))),
            new ExpressionStatement(new InvocationExpression(new MemberReferenceExpression(new IdentifierExpression("laterEvents2"), "AddWithResize"), new IdentifierExpression("item"))),
        }));
    cls.Members.Add(new MethodDeclaration { Name = "Send", ReturnType = new PrimitiveType("void"), Body = body });
    tree.Members.Add(cls);
    string output = Apply(tree);
    Assert(output.Contains("item.name = name;", StringComparison.Ordinal), "Struct Add preserved item.name setup", output);
    Assert(output.Contains("item.parameters = parameters;", StringComparison.Ordinal), "Struct Add preserved item.parameters setup", output);
    Assert(output.Contains("laterEvents2.Add(item);", StringComparison.Ordinal), "Struct Add folded", output);
    Assert(!output.Contains("_items", StringComparison.Ordinal) && !output.Contains("AddWithResize", StringComparison.Ordinal), "Struct Add removed _items and AddWithResize", output);
}

Console.WriteLine($"ALL {passed} ASSERTIONS PASSED.");
