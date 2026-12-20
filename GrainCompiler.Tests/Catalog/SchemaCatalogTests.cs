using GrainCompiler.Tests.Fixtures;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using GrainCompiler.Core.Catalog;

namespace GrainCompiler.Tests.Catalog
{
    public class SchemaCatalogTests
    {
        [Fact]
        public void OrdersTable_HasForeignKeyToCustomer()
        {
            using var connection = SchemaFixture.CreateOpenConnection();
            var catalog = SchemaCatalog.FromSqlite(connection);
            var orders = catalog.Tables["orders"];
            var fk = Assert.Single(orders.ForeignKeys);

            Assert.Equal("orders", fk.FromTable);
            Assert.Equal(new[] { "customer_id" }, fk.FromColumns);
            Assert.Equal("customer", fk.ToTable);
            Assert.Equal(new[] { "id" }, fk.ToColumns);
        }

        private static SchemaCatalog LoadKeysCatalog()
        {
            using var connection = SchemaFixture.CreateKeysConnection();
            return SchemaCatalog.FromSqlite(connection);
        }

        // ---- Problem 9 (katalog deo) ----

        [Fact]
        public void Tables_AreLookedUpCaseInsensitively()
        {
            var catalog = LoadKeysCatalog();

            Assert.Same(catalog.Tables["customer"], catalog.Tables["CUSTOMER"]);
            Assert.NotNull(catalog.Tables["customer"].FindColumn("ID"));
        }

        // ---- Problem 16: INTEGER PRIMARY KEY ----

        [Fact]
        public void IntegerPrimaryKey_IsAKey_EvenWithoutAnIndex()
        {
            var customer = LoadKeysCatalog().Tables["customer"];

            Assert.Equal(new[] { "id" }, customer.PrimaryKey);
            Assert.True(customer.IsUniqueOn(new[] { "id" }));
            Assert.False(customer.IsUniqueOn(new[] { "name" }));
        }

        [Fact]
        public void IntegerPrimaryKey_IsNotNullable_OtherColumnsKeepTheirNullability()
        {
            var extra = LoadKeysCatalog().Tables["customer_extra"];

            Assert.False(extra.FindColumn("customer_id")!.IsNullable);   // alias za rowid
            Assert.True(extra.FindColumn("note")!.IsNullable);
        }

        // ---- Problem 17: složeni primarni ključ ----

        [Fact]
        public void CompositePrimaryKey_IsOneKeyWithBothColumns()
        {
            var items = LoadKeysCatalog().Tables["order_items"];

            Assert.Equal(new[] { "order_id", "product_id" }, items.PrimaryKey);
            Assert.False(items.IsUniqueOn(new[] { "order_id" }));      // jedna kolona NIJE dovoljna
            Assert.False(items.IsUniqueOn(new[] { "product_id" }));
            Assert.True(items.IsUniqueOn(new[] { "order_id", "product_id" }));
            Assert.True(items.IsUniqueOn(new[] { "PRODUCT_ID", "order_id", "qty" }));   // nadskup, bez razlike u slovima
        }

        // ---- Problem 18: složeni UNIQUE ----

        [Fact]
        public void CompositeUnique_IsNotUniquePerColumn()
        {
            var enrollment = LoadKeysCatalog().Tables["enrollment"];

            Assert.False(enrollment.IsUniqueOn(new[] { "student_id" }));
            Assert.False(enrollment.IsUniqueOn(new[] { "course_id" }));
            Assert.True(enrollment.IsUniqueOn(new[] { "student_id", "course_id" }));
        }

        [Fact]
        public void SingleColumnUniqueConstraint_IsAKey()
        {
            using var connection = SchemaFixture.CreateOpenConnection();
            var profile = SchemaCatalog.FromSqlite(connection).Tables["customer_profile"];

            Assert.True(profile.IsUniqueOn(new[] { "customer_id" }));
        }

        [Fact]
        public void PartialAndExpressionUniqueIndexes_AreNotKeys_AndDoNotThrow()
        {
            var account = LoadKeysCatalog().Tables["account"];   // učitavanje ne sme da padne na NULL imenu kolone

            Assert.False(account.IsUniqueOn(new[] { "email" }));
            Assert.Equal(new[] { "id" }, account.PrimaryKey);
        }

        // ---- Problem 19: FK bez ciljne kolone, čudna imena ----

        [Fact]
        public void ForeignKeyWithoutTargetColumn_ResolvesToParentPrimaryKey()
        {
            var ticket = LoadKeysCatalog().Tables["ticket"];

            var fk = Assert.Single(ticket.ForeignKeys);
            Assert.Equal("customer", fk.ToTable);
            Assert.Equal(new[] { "id" }, fk.ToColumns);
        }

        [Fact]
        public void TableNamesWithSpacesAndReservedWords_AreRead()
        {
            var catalog = LoadKeysCatalog();

            var details = catalog.Tables["order details"];
            var fk = Assert.Single(details.ForeignKeys);
            Assert.Equal("group", fk.ToTable);
            Assert.Equal(new[] { "id" }, catalog.Tables["group"].PrimaryKey);
        }
    }
}