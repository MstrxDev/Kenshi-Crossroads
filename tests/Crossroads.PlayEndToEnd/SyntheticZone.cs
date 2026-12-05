// Kenshi: Crossroads C11 assignments 6 and 7. GPL-3.0-or-later.
// A synthetic navmesh zone for the engine-free navigation checks (GoalFace.cs: GF; OverheadLayer.cs: OL): flat ground at height 10 with solid
// boxes cut out of it, walkable decks and ramps over it, built by the pinned engine's own navmesh builder as upstream's navigation tests build one.
// Moved here from GoalFace.cs in C11 A7 so both checks (and tools/gf-baseline.ps1, tools/engine-ab.ps1) share one scene builder.
using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;

namespace Crossroads.Play.Tests;

/// <summary>A synthetic zone: flat ground at height 10 (the terrain everywhere), with solid boxes cut out of it and walkable quads over it.</summary>
sealed class SyntheticZone
{
    static readonly NavBuildSettings Settings = new() { Threads = 4 };

    public const float GroundY = 10;
    public readonly ZoneGeometry G;

    public SyntheticZone(ZoneCoordinate zone)
    {
        var (ox, oz) = WorldLayout.ZoneOrigin(zone);
        G = new ZoneGeometry { Zone = zone, ZoneMin = new((float)ox, (float)oz), ZoneMax = new((float)ox + WorldLayout.ZoneSize, (float)oz + WorldLayout.ZoneSize), Margin = 72 };
        float m = 72;
        Quad(new(G.ZoneMin.X - m, GroundY, G.ZoneMin.Y - m), new(G.ZoneMax.X + m, GroundY, G.ZoneMax.Y + m));
    }

    public float X0 => G.ZoneMin.X;
    public float Z0 => G.ZoneMin.Y;

    /// <summary>A walkable horizontal quad at min.Y (the ground, a deck or a floor).</summary>
    public void Quad(Vector3 min, Vector3 max)
    {
        int a = G.AddVertex(new(min.X, min.Y, min.Z)), b = G.AddVertex(new(max.X, min.Y, min.Z));
        int c = G.AddVertex(new(max.X, min.Y, max.Z)), d = G.AddVertex(new(min.X, min.Y, max.Z));
        G.AddTriangle(a, d, c, NavArea.Ground);
        G.AddTriangle(a, c, b, NavArea.Ground);
    }

    /// <summary>A walkable ramp along X from (x0, y0) to (x1, y1), between z0 and z1.</summary>
    public void Ramp(float x0, float y0, float x1, float y1, float z0, float z1)
    {
        int a = G.AddVertex(new(x0, y0, z0)), b = G.AddVertex(new(x1, y1, z0));
        int c = G.AddVertex(new(x1, y1, z1)), d = G.AddVertex(new(x0, y0, z1));
        // Wound as Quad's: up-facing whichever way the ramp runs along X.
        if (x1 > x0) { G.AddTriangle(a, d, c, NavArea.Ground); G.AddTriangle(a, c, b, NavArea.Ground); }
        else { G.AddTriangle(a, b, c, NavArea.Ground); G.AddTriangle(a, c, d, NavArea.Ground); }
    }

    /// <summary>A solid box that cuts the mesh away under and inside it (its own faces are not walkable).</summary>
    public void Box(Vector3 min, Vector3 max)
    {
        var v = new int[8];
        for (int i = 0; i < 8; i++) v[i] = G.AddVertex(new((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z));
        int[][] quads = [[0, 4, 6, 2], [1, 3, 7, 5], [0, 1, 5, 4], [2, 6, 7, 3], [0, 2, 3, 1], [4, 5, 7, 6]];
        foreach (var q in quads) { G.AddTriangle(v[q[0]], v[q[1]], v[q[2]], NavArea.Null); G.AddTriangle(v[q[0]], v[q[2]], v[q[3]], NavArea.Null); }
        G.Carvers.Add(new NavVolume([new(min.X, min.Z), new(max.X, min.Z), new(max.X, max.Z), new(min.X, max.Z)], min.Y, max.Y));
    }

    public void Door(string owner, float x0, float z0, float x1, float z1) =>
        G.Painters.Add(new NavVolume([new(x0, z0), new(x1, z0), new(x1, z1), new(x0, z1)], 0, 40) { Owner = owner });

    /// <summary>The published mesh (pruned to what the seeds reach, as the game keeps it) and the walkability over it, the terrain at GroundY.</summary>
    public NavmeshWalkability Walk(out NavWorld world)
    {
        G.Seeds.Add(new(X0 + 500, GroundY, Z0 + 500));
        world = NavWorld.Empty.With(ZoneNavMeshBuilder.Build(G, Settings, out _).WithoutPruned());
        var walk = new NavmeshWalkability((x, z) => GroundY);
        walk.SetWorld(world);
        return walk;
    }
}
