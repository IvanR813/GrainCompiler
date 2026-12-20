using System;
using GrainCompiler.Core.Frontend;
using SqlParser.Ast;
using Xunit;

namespace GrainCompiler.Tests.Frontend;

public class SqlFrontendTests
{
    [Fact]
    public void TwoStatements_ThrowsNotSupported_InsteadOfDroppingTheSecond()
    {
        Assert.Throws<NotSupportedException>(() =>
            new SqlFrontend().Parse("SELECT id FROM customer; SELECT id FROM orders"));
    }

    [Fact]
    public void TrailingSemicolon_IsStillOneStatement()
    {
        var statement = new SqlFrontend().Parse("SELECT id FROM customer;");

        Assert.IsType<Statement.Select>(statement);
    }

    [Fact]
    public void EmptyInput_Throws()
    {
        Assert.ThrowsAny<Exception>(() => new SqlFrontend().Parse("   "));
    }
}