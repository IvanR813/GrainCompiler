using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using GrainCompiler.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Tests.Semantics
{
    /// Zajednički pomoćnici za testove analyzer-a i detektora (katalozi, SQL -> plan,
    /// ručno građenje plana bez parsera).
    internal static class TestPlans
    {
        public static SchemaCatalog CustomerCatalog() => Load(SchemaFixture.CreateOpenConnection());

        public static SchemaCatalog ChainCatalog() => Load(SchemaFixture.CreateChainConnection());

        // Katalog se čita odmah i u celosti, pa se konekcija može zatvoriti.
        private static SchemaCatalog Load(SqliteConnection connection)
        {
            using (connection)
            {
                return SchemaCatalog.FromSqlite(connection);
            }
        }

        public static RelNode BuildPlan(string sql) =>
            new RelNodeBuilder().Build(new SqlFrontend().Parse(sql));

        // Koren plana iz SQL-a je ProjectNode, a ispod njega AggregateNode.
        public static AggregateNode AggregateOf(RelNode plan)
        {
            var project = Assert.IsType<ProjectNode>(plan);
            return Assert.IsType<AggregateNode>(project.Input);
        }

        public static ScanNode Scan(string table, string? alias = null) =>
            new() { TableName = table, Alias = alias };

        public static ColumnRef Col(string table, string column) =>
            new() { Table = table, Column = column };

        public static Comparison Eq(ColumnRef left, ColumnRef right) =>
            new() { Left = left, Op = "=", Right = right };

        public static JoinNode Join(RelNode left, ScanNode right, Expr on) =>
            new() { Left = left, Right = right, Kind = JoinKind.Inner, On = on };

        public static AggregateExpr SumOf(ColumnRef argument) =>
            new() { Kind = AggregateKind.Sum, Argument = argument };

        public static AggregateNode AggregateOver(RelNode input, IReadOnlyList<Expr> groupKeys, params AggregateExpr[] aggregates) =>
            new() { Input = input, GroupKeys = groupKeys, Aggregates = aggregates 
        };
    }
}
