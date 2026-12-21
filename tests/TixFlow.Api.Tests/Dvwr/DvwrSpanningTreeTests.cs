using TixFlow.WaitingRoom.Core.Membership;
using TixFlow.WaitingRoom.Core.Primitives;

namespace TixFlow.Api.Tests.Dvwr;

public sealed class DvwrSpanningTreeTests
{
    [Fact]
    public void AddNode_AddsExactlyOneEdgeDeterministicallyAndKeepsTreeBalanced()
    {
        var treeA = SpanningTree.CreateSingleNode(new NodeId(1));
        var treeB = SpanningTree.CreateSingleNode(new NodeId(1));

        for (uint id = 2; id <= 8; id++)
        {
            var beforeEdges = treeA.Edges.Count;
            treeA = treeA.AddNode(new NodeId(id));
            treeB = treeB.AddNode(new NodeId(id));

            Assert.True(treeA.IsValidSpanningTree());
            Assert.Equal(beforeEdges + 1, treeA.Edges.Count);
            Assert.True(treeA.HasSameTopology(treeB));
            Assert.Equal(treeA.IterationNumber, treeB.IterationNumber);
        }

        Assert.Equal(8, treeA.Nodes.Count);
        Assert.Equal(7, treeA.Edges.Count);
        Assert.Equal(7UL, treeA.IterationNumber);
    }

    [Fact]
    public void RemoveNode_ReconnectsMultipleDisconnectedSubtreesIntoSingleValidSpanningTree()
    {
        // Star topology centered at node 1: removing node 1 disconnects 5 isolated nodes
        var edges = new[]
        {
            new SpanningTreeEdge(new NodeId(1), new NodeId(2)),
            new SpanningTreeEdge(new NodeId(1), new NodeId(3)),
            new SpanningTreeEdge(new NodeId(1), new NodeId(4)),
            new SpanningTreeEdge(new NodeId(1), new NodeId(5)),
            new SpanningTreeEdge(new NodeId(1), new NodeId(6)),
        };

        var star = new SpanningTree(
            iterationNumber: 5UL,
            nodes: [new NodeId(1), new NodeId(2), new NodeId(3), new NodeId(4), new NodeId(5), new NodeId(6)],
            edges: edges);

        Assert.True(star.IsValidSpanningTree());

        var afterHubCrash = star.RemoveNode(new NodeId(1));

        Assert.True(afterHubCrash.IsValidSpanningTree());
        Assert.Equal(6UL, afterHubCrash.IterationNumber);
        Assert.Equal(5, afterHubCrash.Nodes.Count);
        Assert.Equal(4, afterHubCrash.Edges.Count);
        Assert.False(afterHubCrash.ContainsNode(new NodeId(1)));

        // Identical removal on another node yields the exact same topology
        var afterHubCrashPeer = star.RemoveNode(new NodeId(1));
        Assert.True(afterHubCrash.HasSameTopology(afterHubCrashPeer));
    }

    [Fact]
    public void ReconstructFromScratch_IsIndependentOfInputOrder()
    {
        NodeId[] orderA = [new(8), new(3), new(1), new(5), new(2), new(7)];
        NodeId[] orderB = [new(1), new(2), new(3), new(5), new(7), new(8)];

        var rebuiltA = SpanningTree.ReconstructFromScratch(orderA, iterationNumber: 12UL);
        var rebuiltB = SpanningTree.ReconstructFromScratch(orderB, iterationNumber: 12UL);

        Assert.True(rebuiltA.IsValidSpanningTree());
        Assert.True(rebuiltA.HasSameTopology(rebuiltB));
        Assert.Equal(12UL, rebuiltA.IterationNumber);
    }

    [Fact]
    public void GetNextHopToward_FindsUniqueShortestPathNeighborOnTree()
    {
        // Line: 1 - 2 - 3 - 4
        var line = new SpanningTree(
            iterationNumber: 3UL,
            nodes: [new NodeId(1), new NodeId(2), new NodeId(3), new NodeId(4)],
            edges:
            [
                new SpanningTreeEdge(new NodeId(1), new NodeId(2)),
                new SpanningTreeEdge(new NodeId(2), new NodeId(3)),
                new SpanningTreeEdge(new NodeId(3), new NodeId(4)),
            ]);

        Assert.Equal(new NodeId(1), line.GetNextHopToward(new NodeId(1), new NodeId(1)));
        Assert.Equal(new NodeId(3), line.GetNextHopToward(new NodeId(4), new NodeId(1)));
        Assert.Equal(new NodeId(2), line.GetNextHopToward(new NodeId(3), new NodeId(1)));
        Assert.Equal(new NodeId(1), line.GetNextHopToward(new NodeId(2), new NodeId(1)));
        Assert.Equal(new NodeId(2), line.GetNextHopToward(new NodeId(1), new NodeId(4)));
    }
}
