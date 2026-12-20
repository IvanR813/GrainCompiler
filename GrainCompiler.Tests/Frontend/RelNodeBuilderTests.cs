using System.Linq;
using GrainCompiler.Core.Frontend;
using GrainCompiler.Core.Ir;
using SqlParser;
using SqlParser.Ast;
using Xunit;

namespace GrainCompiler.Tests.Frontend
{
    public class RelNodeBuilderTests
    {
        [Fact]
        public void Build_SimpleSelectWithoutJoin_ReturnsScanNode()
        {
            var statement = new SqlQueryParser().Parse("SELECT id FROM customer").First();

            var plan = new RelNodeBuilder().Build(statement);

            // Koren stabla je sada ProjectNode, a unutar njega je ScanNode
            var project = Assert.IsType<ProjectNode>(plan);
            var scan = Assert.IsType<ScanNode>(project.Input);

            Assert.Equal("customer", scan.TableName);
            Assert.Null(scan.Alias);
        }

        [Fact]
        public void Build_SimpleSelectWithAlias_CapturesAlias()
        {
            var statement = new SqlQueryParser().Parse("SELECT id FROM customer c").First();

            var plan = new RelNodeBuilder().Build(statement);

            // Koren stabla je sada ProjectNode, a unutar njega je ScanNode
            var project = Assert.IsType<ProjectNode>(plan);
            var scan = Assert.IsType<ScanNode>(project.Input);

            Assert.Equal("customer", scan.TableName);
            Assert.Equal("c", scan.Alias);
        }

        [Fact]
        public void Build_ComplexQueryWithJoinWhereAndGroupBy_ReturnsCorrectTree()
        {
            // 1. ARRANGE
            var sql = @"
        SELECT c.id, SUM(o.amount)
        FROM customer c
        JOIN orders o ON c.id = o.customer_id
        WHERE c.status = 42
        GROUP BY c.id";

            var parser = new SqlParser.Parser();
            var ast = parser.ParseSql(sql);
            var builder = new RelNodeBuilder();

            // 2. ACT
            RelNode result = builder.Build(ast[0]);

            // 3. ASSERT
            // Koren mora biti ProjectNode
            var projectNode = Assert.IsType<ProjectNode>(result);

            // Ispod ProjectNode treba biti AggregateNode
            var aggNode = Assert.IsType<AggregateNode>(projectNode.Input);
            Assert.Single(aggNode.GroupKeys);
            Assert.Single(aggNode.Aggregates);

            // Ispod AggregateNode treba biti FilterNode
            var filterNode = Assert.IsType<FilterNode>(aggNode.Input);
            Assert.IsType<Comparison>(filterNode.Predicate);

            // Ispod FilterNode treba biti JoinNode
            var joinNode = Assert.IsType<JoinNode>(filterNode.Input);
            Assert.Equal(JoinKind.Inner, joinNode.Kind);

            // Lijeva i desna strana JOIN-a su ScanNode-ovi
            var leftScan = Assert.IsType<ScanNode>(joinNode.Left);
            var rightScan = Assert.IsType<ScanNode>(joinNode.Right);

            Assert.Equal("customer", leftScan.TableName);
            Assert.Equal("orders", rightScan.TableName);
        }
    }
}