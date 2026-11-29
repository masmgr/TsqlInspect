using TsqlInspect.Features.Dependencies;

namespace TsqlInspect.Tests;

public class DependencyGraphTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task BothDirectionsTraverseSharedNodesWithinDepth(int depth, bool reachesC)
    {
        var graph = new DependencyGraph(DependencyNode.Local("dbo", "A", 1, "P", "root", 0));
        var references = new[] { (From: 1, To: 2), (From: 2, To: 1), (From: 3, To: 2) };
        foreach (var outgoing in new[] { true, false })
        {
            await graph.ExpandAsync(depth, outgoing, (node, level) =>
            {
                var neighbours = references.Where(edge => (outgoing ? edge.From : edge.To) == node.ObjectId)
                    .Select(edge => outgoing ? edge.To : edge.From)
                    .Select(id => new DependencyLink(DependencyNode.Local("dbo", "ABC"[id - 1].ToString(), id,
                        "P", outgoing ? "referenced" : "referencing", level), "sql_reference")).ToList();
                return Task.FromResult(neighbours);
            });
        }

        Assert.NotNull(graph.FindEdge("dbo.A", "dbo.B"));
        Assert.NotNull(graph.FindEdge("dbo.B", "dbo.A"));
        Assert.Equal(reachesC, graph.FindEdge("dbo.C", "dbo.B") is not null);
        Assert.Equal(reachesC ? 3 : 2, graph.Edges.Count());
    }
}
