using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Core.Semantics
{
    /// Grain u datoj tački plana = skup GrainUnit-a čiji "proizvod"
    /// određuje granularnost trenutnog reda (sekcija 4.3).
    public sealed class GrainDescriptor
    {
        public required IReadOnlyList<GrainUnit> Units { get; init; }

        /// Koren prima GOTOVU jedinicu (istu instancu koju analyzer drži u svom
        /// registru). Stara verzija Root(tableName, alias) je pravila NOVU
        /// instancu i tako cepala identitet jedinice (problem 1).
        public static GrainDescriptor Root(GrainUnit unit) => new() { Units = [unit] };

        public GrainDescriptor Extend(GrainUnit newUnit) => new() { Units = [.. Units, newUnit] };

        /// Jedinice grain-a koje NE određuju red merne jedinice nego se, naprotiv,
        /// mogu da ga umnože (kandidati za fan-out / chasm granu).
        /// Zamenjuje staru proveru "predak po ParentUnit": ta je puštala lažno
        /// "bezbedno" kad je mera u tabeli koja je u bazi roditelj (npr. FROM orders
        /// JOIN customer, SUM(customer.x)).
        public IEnumerable<GrainUnit> UnrelatedTo(GrainUnit measureUnit) =>
            Units.Where(u => !ReferenceEquals(u, measureUnit) && !measureUnit.Determines(u));
    }
}