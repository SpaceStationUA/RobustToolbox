using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.BroadPhase;
using Robust.Shared.Physics.Dynamics;

namespace Robust.Shared.Tests.Physics
{
    [TestFixture]
    [TestOf(typeof(B2DynamicTree<>))]
    internal sealed class B2DynamicTree_Test
    {
        private static Box2[] aabbs1 =
        {
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            new(-3, 3, -3, 3), // point off to the bottom left
            new(-3, -3, -3, -3), // point off to the top left
            new(3, 3, 3, 3), // point off to the bottom right
            new(3, -3, 3, -3), // point off to the top right
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(3), //6x6 square
            new(-3, 3, -3, 3), // point off to the bottom left
            new(-3, -3, -3, -3), // point off to the top left
            new(3, 3, 3, 3), // point off to the bottom right
            new(3, -3, 3, -3), // point off to the top right
        };

        // Pirate: compare the bounded walk with filtering the original callback sequence.
        [TestCase(0f)]
        [TestCase(0.5f)]
        public void LimitedRayPreservesHitOrderAndEndpoint(float extension)
        {
            IBroadPhase tree = new DynamicTreeBroadPhase(extension);
            DynamicTree.Proxy Add(int index, Box2 bounds)
            {
                var proxy = new FixtureProxy(default, null!, null!, bounds, "", null!, index);
                return tree.AddProxy(ref proxy);
            }

            var endpoint = new Box2(2, 2, 3, 3);
            Add(0, Box2.UnitCentered);
            Add(1, endpoint);
            Add(2, new Box2(7, 7, 8, 8));
            Add(3, new Box2(2.25f, 2.25f, 3, 3));
            Add(4, endpoint);
            var enlarged = Add(5, new Box2(9, 9, 10, 10));
            tree.Tree.EnlargeProxy(enlarged, new Box2(1, 1, 11, 11));
            tree.Rebuild(true);

            var ray = new Ray(Vector2.Zero, Vector2.Normalize(Vector2.One));
            Assert.That(ray.Intersects(endpoint, out var end, out _), Is.True);
            foreach (var limit in new[] { 0f, MathF.BitDecrement(end), end, float.PositiveInfinity })
            {
                var expected = new List<(int, Vector2, float)>();
                var actual = new List<(int, Vector2, float)>();
                tree.QueryRay((in FixtureProxy proxy, in Vector2 point, float distance) =>
                {
                    if (distance <= limit)
                        expected.Add((proxy.ChildIndex, point, distance));
                    return true;
                }, ray);
                DynamicTreeBroadPhase.QueryRayLimited(tree, (in FixtureProxy proxy, in Vector2 point, float distance) =>
                {
                    if (float.IsFinite(limit))
                        Assert.That(proxy.ChildIndex, Is.Not.EqualTo(2), "Far proxy should have been pruned");
                    if (distance <= limit)
                        actual.Add((proxy.ChildIndex, point, distance));
                    return true;
                }, ray, limit);
                Assert.That(actual, Is.EqualTo(expected));
                if (limit == end)
                    Assert.That(actual.Select(hit => hit.Item1), Is.EquivalentTo(new[] { 0, 1, 4, 5 }));
            }
        }

        [TestCase(0f)]
        [TestCase(float.Epsilon)]
        public void LimitedRayPreservesSlabBoundaryHits(float x)
        {
            var tree = new B2DynamicTree<int>(aabbExtendSize: 0f);
            tree.CreateProxy(new Box2(0, 5, 1, 6), uint.MaxValue, 0);
            tree.CreateProxy(new Box2(-1, 5, 0, 6), uint.MaxValue, 1);
            var ray = new Ray(Vector2.Zero, new Vector2(x, 1));
            const float limit = 1f;

            // Both boxes are past the limit, but a boundary hit can have a NaN entry distance.
            static bool Visit(ref List<float> hits, DynamicTree.Proxy proxy, in Vector2 point, float distance)
            {
                if (distance > limit)
                    return true;

                hits.Add(distance);
                return true;
            }

            var expected = new List<float>();
            var actual = new List<float>();
            tree.RayCast(ref expected, Visit, ray);
            tree.RayCast(ref actual, Visit, ray, limit);
            Assert.That(expected.Any(float.IsNaN), Is.True);
            Assert.That(actual, Is.EqualTo(expected));
        }

        // Pirate: a zero-area query has the same inclusive edges and visitation order as the point walk.
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(10)]
        public void TouchingCornersRespectEarlyExit(int limit)
        {
            var tree = new B2DynamicTree<int>(aabbExtendSize: 0f);
            var point = new Vector2(-3, 7);
            var area = new Box2(point, point);
            var expected = new List<int>();
            var actual = new List<int>();

            bool Collect(ref List<int> hits, DynamicTree.Proxy leaf)
            {
                hits.Add(tree.GetUserData(leaf));
                return hits.Count < limit;
            }

            tree.Query(ref actual, Collect, area);
            Assert.That(actual, Is.Empty);
            for (var y = 0; y < 4; y++)
            for (var x = 0; x < 4; x++)
                tree.CreateProxy(new Box2(x - 5, y + 5, x - 4, y + 6), uint.MaxValue, y * 4 + x);

            tree.Query(ref expected, Collect, point);
            tree.Query(ref actual, Collect, area);
            Assert.That(actual, Has.Count.EqualTo(Math.Min(4, limit)));
            Assert.That(actual, Is.EqualTo(expected));
        }

        [Test]
        public void ClearReleasesOnlyAllocatedLeaves()
        {
            var tree = new B2DynamicTree<string>(capacity: 4);
            var expected = new HashSet<string>();

            // Do some bullshit to spam the tree.
            for (var i = 0; i < 100; i++)
            {
                var value = i.ToString();
                var id = tree.CreateProxy(Box2.UnitCentered.Translated(new Vector2(i, 0)), uint.MaxValue, value);
                if (i % 3 == 0)
                    tree.DestroyProxy(id);
                else
                    expected.Add(value);
            }

            tree.Rebuild(true);
            var capacity = tree.Capacity;
            var removed = new HashSet<string>();
            tree.Clear(ref removed, static (ref HashSet<string> values, in string value) =>
                Assert.That(values.Add(value), Is.True, "Each live leaf must be released exactly once"));
            Assert.That(removed, Is.EquivalentTo(expected));
            Assert.That(tree.NodeCount, Is.Zero);
            Assert.That(tree.ProxyCount, Is.Zero);
            Assert.That(tree.Capacity, Is.EqualTo(capacity));
            tree.Clear(ref removed, static (ref HashSet<string> values, in string value) => Assert.Fail("Already empty"));
            tree.Query(_ => { Assert.Fail("Cleared tree must not return leaves"); return false; }, Box2.UnitCentered.Enlarged(6767));

            var proxy = tree.CreateProxy(Box2.UnitCentered, uint.MaxValue, "new");
            tree.MoveProxy(proxy, Box2.UnitCentered.Enlarged(1));
            Assert.That(tree.GetUserData(proxy), Is.EqualTo("new"));
            tree.Rebuild(true);
            tree.DestroyProxy(proxy);
            Assert.That(tree.NodeCount, Is.Zero);
        }

        [Test]
        public void InvalidIndicesThrow()
        {
            var tree = new B2DynamicTree<int>();
            Assert.Throws<IndexOutOfRangeException>(() =>
                tree.PartitionMid(new DynamicTree.Proxy[64], new Vector2[4], 64));
        }

        [Test]
        public void AddAndQuery()
        {
            var dt = new B2DynamicTree<int>();

            for (var i = 0; i < aabbs1.Length; ++i)
            {
                dt.CreateProxy(aabbs1[i], uint.MaxValue, i);
            }

            var point = new Vector2(0, 0);
            var box2 = Box2.CenteredAround(point, new Vector2(0.1f, 0.1f));

            var results = new HashSet<int>();

            dt.Query(proxy =>
            {
                results.Add(dt.GetUserData(proxy));
                return true;
            }, box2);

            Assert.Multiple(() =>
            {
                for (var i = 0; i < aabbs1.Length; i++)
                {
                    var aabb = aabbs1[i];

                    if (aabb.Intersects(box2))
                    {
                        Assert.That(results, Does.Contain(i));
                    }
                }
            });
        }

        [Test]
        public void RebuildFullPreservesQueries()
        {
            var dt = new B2DynamicTree<int>();

            for (var i = 0; i < aabbs1.Length; ++i)
            {
                dt.CreateProxy(aabbs1[i], uint.MaxValue, i);
            }

            dt.Rebuild(true);

            var point = new Vector2(0, 0);
            var box = Box2.CenteredAround(point, new Vector2(0.1f, 0.1f));
            var results = new HashSet<int>();

            dt.Query(proxy =>
            {
                results.Add(dt.GetUserData(proxy));
                return true;
            }, box);

            Assert.Multiple(() =>
            {
                for (var i = 0; i < aabbs1.Length; i++)
                {
                    if (aabbs1[i].Intersects(box))
                    {
                        Assert.That(results, Does.Contain(i));
                    }
                }
            });
        }
    }
}
