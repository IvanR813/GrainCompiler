namespace GrainCompiler.Core.Ir
{
    /// <summary>
    /// Plan koji pravi RelNodeBuilder uvek ima isti oblik:
    ///
    ///     Project → [Aggregate] → [Filter] → Join(Join(Scan, Scan), Scan) ...
    ///
    /// Ova klasa ga jednom rastavi na delove, da codegen, orakl i popravke ne bi svaki za sebe
    /// silazili kroz stablo. Ako se oblik plana ikad promeni, menja se samo ovde.
    /// </summary>
    public sealed class PlanParts
    {
        public required ProjectNode Project { get; init; }
        public AggregateNode? Aggregate { get; init; }
        public FilterNode? Filter { get; init; }

        /// Deo ispod filtera: jedan ScanNode ili lanac JoinNode-ova.
        public required RelNode Joins { get; init; }

        /// Sve ispod agregata (Filter + Joins). To je ulaz za QueryFacts.
        public RelNode Input => (RelNode?)Filter ?? Joins;

        public static PlanParts Of(RelNode plan)
        {
            if (plan is not ProjectNode project)
                throw new NotSupportedException($"Koren plana mora biti ProjectNode, dobijeno: {plan.GetType().Name}");

            var node = project.Input;

            AggregateNode? aggregate = null;
            if (node is AggregateNode a)
            {
                aggregate = a;
                node = a.Input;
            }

            FilterNode? filter = null;
            if (node is FilterNode f)
            {
                filter = f;
                node = f.Input;
            }

            if (node is not (ScanNode or JoinNode))
                throw new NotSupportedException($"Neočekivan čvor ispod filtera: {node.GetType().Name}");

            return new PlanParts { Project = project, Aggregate = aggregate, Filter = filter, Joins = node };
        }
    }
}
