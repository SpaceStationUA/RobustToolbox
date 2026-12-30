using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Robust.Client.Graphics.Clyde
{
    internal partial class Clyde
    {
        internal enum WgpuGridAppendAction
        {
            ExtendActive,
            StartNew,
            Flush,
        }

        private int _wgpuGridBatchIndex = -1;
        private ClydeHandle _wgpuGridBatchTextureId;
        private ClydeHandle _wgpuGridBatchShaderInstance;
        private Matrix3x2 _wgpuGridBatchMatrix;
        private Vector4 _wgpuGridBatchScreenUvRect;

        /// <summary>
        /// Vectorized ushort index rebasing: <c>dst[i] = (ushort)(src[i] - sourceVertexStart + vertexStart)</c>.
        /// Processes 8 indices per iteration with <see cref="Vector128{T}"/> add/sub and a scalar tail.
        /// </summary>
        internal static void RebaseIndicesSimd(ReadOnlySpan<ushort> src, Span<ushort> dst, int sourceVertexStart, int vertexStart)
        {
            if (dst.Length < src.Length)
                throw new ArgumentException("Destination span is shorter than source span.", nameof(dst));

            var i = 0;
            var delta = vertexStart - sourceVertexStart;
            ref var srcRef = ref MemoryMarshal.GetReference(src);
            ref var dstRef = ref MemoryMarshal.GetReference(dst);

            if (delta == 0)
            {
                src.CopyTo(dst[..src.Length]);
                return;
            }

            if (delta > 0)
            {
                var deltaVec = Vector128.Create(unchecked((ushort) delta));
                for (; i + 8 <= src.Length; i += 8)
                {
                    var v = Vector128.LoadUnsafe(ref srcRef, (nuint) i);
                    Vector128.StoreUnsafe(Vector128.Add(v, deltaVec), ref dstRef, (nuint) i);
                }
            }
            else
            {
                var deltaVec = Vector128.Create(unchecked((ushort) (-delta)));
                for (; i + 8 <= src.Length; i += 8)
                {
                    var v = Vector128.LoadUnsafe(ref srcRef, (nuint) i);
                    Vector128.StoreUnsafe(Vector128.Subtract(v, deltaVec), ref dstRef, (nuint) i);
                }
            }

            for (; i < src.Length; i++)
                dst[i] = unchecked((ushort) (src[i] - sourceVertexStart + vertexStart));
        }

        internal static bool WgpuGridBatchKeyMatches(
            ClydeHandle activeTexture,
            ClydeHandle activeShader,
            in Matrix3x2 activeMatrix,
            in Vector4 activeScreenUvRect,
            ClydeHandle texture,
            ClydeHandle shader,
            in Matrix3x2 matrix,
            in Vector4 screenUvRect)
        {
            return activeTexture == texture &&
                   activeShader == shader &&
                   activeMatrix.M11 == matrix.M11 && activeMatrix.M12 == matrix.M12 &&
                   activeMatrix.M21 == matrix.M21 && activeMatrix.M22 == matrix.M22 &&
                   activeMatrix.M31 == matrix.M31 && activeMatrix.M32 == matrix.M32 &&
                   activeScreenUvRect == screenUvRect;
        }

        internal static WgpuGridAppendAction WgpuGridPlanAppend(
            bool hasActive,
            bool sameKey,
            int activeBatchQuads,
            int availableQuads,
            int quadsRemaining,
            int maxBatchQuads,
            out int takeQuads)
        {
            takeQuads = 0;
            if (availableQuads <= 0 || quadsRemaining <= 0)
                return WgpuGridAppendAction.Flush;

            if (hasActive && sameKey && activeBatchQuads < maxBatchQuads)
            {
                var canTake = Math.Min(availableQuads, maxBatchQuads - activeBatchQuads);
                if (canTake > 0)
                {
                    takeQuads = Math.Min(quadsRemaining, canTake);
                    return WgpuGridAppendAction.ExtendActive;
                }
            }

            takeQuads = Math.Min(quadsRemaining, Math.Min(availableQuads, maxBatchQuads));
            return WgpuGridAppendAction.StartNew;
        }

        private void _drawGridsWebGpu(Viewport viewport, Box2 worldAABB, Box2Rotated worldBounds, IEye eye)
        {
            var mapId = eye.Position.MapId;
            if (!_mapSystem.MapExists(mapId))
            {
                // fall back to nullspace map
                mapId = MapId.Nullspace;
            }

            _grids.Clear();
            _wgpuLastDrawnChunks = 0;
            _mapSystem.FindGridsIntersecting(mapId, worldBounds, ref _grids);

            var gridOverlays = GetOverlaysForSpace(OverlaySpace.WorldSpaceGrids);
            var atlasTexture = (ClydeTexture) _tileDefinitionManager.TileTextureAtlas;
            var atlasHandle = atlasTexture.TextureId;

            foreach (var mapGrid in _grids)
            {
                if (!_mapChunkData.TryGetValue(mapGrid, out var data))
                {
                    continue;
                }

                var renderScale = viewport.RenderScale;
                var renderSize = viewport.Size;
                if (viewport.WgpuHdrActive && viewport.WgpuHdrRenderTarget != null)
                {
                    renderSize = GetActiveViewportSceneRt(viewport).Size;
                    renderScale = GetWgpuEffectiveRenderScale(viewport, renderSize);
                }

                var matrix = _transformSystem.GetWorldMatrix(mapGrid);
                matrix.Translation += GetPixelSnapOffset(
                    matrix.Translation,
                    eye.Position.Position + eye.Offset,
                    eye.Rotation,
                    eye.Scale * renderScale *
                        new Vector2(EyeManager.PixelsPerMeter, -EyeManager.PixelsPerMeter),
                    renderSize);

                var enumerator = _mapSystem.GetMapChunks(mapGrid.Owner, mapGrid.Comp, worldBounds);

                // Handle base texture updates.
                while (enumerator.MoveNext(out var chunk))
                {
                    DebugTools.Assert(chunk.FilledTiles > 0);
                    var datum = EnsureChunkInitialized(data, chunk, mapGrid);

                    if (!datum.Dirty)
                        continue;

                    _updateChunkMesh(mapGrid, chunk, datum);

                    if (!_drawTileEdges)
                        continue;

                    // Dirty edge tiles for next step.
                    datum.EdgeDirty = true;

                    for (var x = -1; x <= 1; x++)
                    {
                        for (var y = -1; y <= 1; y++)
                        {
                            var neighbor = chunk.Indices + new Vector2i(x, y);

                            if (!mapGrid.Comp.Chunks.TryGetValue(neighbor, out var neighborChunk))
                                continue;

                            var neighborDatum = EnsureChunkInitialized(data, neighborChunk, mapGrid);
                            neighborDatum.EdgeDirty = true;
                        }
                    }
                }

                // Handle edge sprites.
                if (_drawTileEdges)
                {
                    enumerator = _mapSystem.GetMapChunks(mapGrid.Owner, mapGrid.Comp, worldBounds);
                    while (enumerator.MoveNext(out var chunk))
                    {
                        var datum = data[chunk.Indices];
                        if (datum.EdgeDirty)
                            _updateChunkEdges(mapGrid, chunk, datum);
                    }
                }

                enumerator = _mapSystem.GetMapChunks(mapGrid.Owner, mapGrid.Comp, worldBounds);

                // Emit chunk geometry into the shared WebGPU batch queue, preserving GL draw order.
                BreakBatch();
                _wgpuGridBatchIndex = -1;
                while (enumerator.MoveNext(out var chunk))
                {
                    var datum = data[chunk.Indices];
                    DebugTools.Assert(datum.TileCount > 0);

                    if (datum.TileCount > 0)
                    {
                        _wgpuLastDrawnChunks++;
                        EmitWgpuGridGeometry(
                            datum.WgpuVertices,
                            datum.WgpuIndices,
                            datum.WgpuVertexCount,
                            datum.WgpuIndexCount,
                            datum.TileCount,
                            atlasHandle,
                            matrix);
                    }

                    if (_drawTileEdges && datum.EdgeCount > 0)
                    {
                        EmitWgpuGridGeometry(
                            datum.WgpuEdgeVertices,
                            datum.WgpuEdgeIndices,
                            datum.WgpuEdgeVertexCount,
                            datum.WgpuEdgeIndexCount,
                            datum.EdgeCount,
                            atlasHandle,
                            matrix);
                    }
                }

                var requiresFlush = false;
                foreach (var overlay in gridOverlays)
                {
                    if (overlay is not IGridOverlay iGrid)
                    {
                        if (!_erroredGridOverlays.Add(overlay.GetType()))
                        {
                            _clydeSawmill.Error($"Tried to render grid overlay {overlay.GetType()} that doesn't implement {nameof(IGridOverlay)}");
                        }

                        continue;
                    }

                    iGrid.Grid = mapGrid;
                    iGrid.RequiresFlush = false;
                    RenderSingleWorldOverlay(overlay, viewport, OverlaySpace.WorldSpaceGrids, worldAABB, worldBounds);
                    requiresFlush |= iGrid.RequiresFlush;
                }

                if (requiresFlush)
                {
                    FlushRenderQueue();
                }
            }

            CullEmptyChunks();
        }

        private int _wgpuLastDrawnChunks;

        private void EmitWgpuGridGeometry(
            Vertex2D[]? vertices,
            ushort[]? indices,
            int vertexCount,
            int indexCount,
            int quadCount,
            ClydeHandle textureId,
            in Matrix3x2 matrix)
        {
            if (quadCount <= 0 || vertices == null || indices == null)
                return;

            const int vertexStride = 4;
            var quadIndexCount = GetQuadBatchIndexCount();
            var availableQuads = Math.Min(vertexCount / vertexStride, indexCount / quadIndexCount);
            if (quadCount > availableQuads)
                quadCount = availableQuads;
            if (quadCount <= 0)
                return;

            var primitiveType = GetQuadBatchPrimitiveType();
            var sourceQuad = 0;
            var quadsRemaining = quadCount;

            while (quadsRemaining > 0)
            {
                var hasActive = _wgpuGridBatchIndex >= 0 && _wgpuGridBatchIndex < _queuedRenderCommands.Count;
                var sameKey = hasActive &&
                              WgpuGridBatchKeyMatches(
                                  _wgpuGridBatchTextureId,
                                  _wgpuGridBatchShaderInstance,
                                  in _wgpuGridBatchMatrix,
                                  in _wgpuGridBatchScreenUvRect,
                                  textureId,
                                  _defaultShader.Handle,
                                  in matrix,
                                  in _queuedScreenUvRect);
                var activeBatchQuads = hasActive
                    ? _queuedRenderCommands[_wgpuGridBatchIndex].DrawBatch.Count / quadIndexCount
                    : 0;
                var batchAvailableQuads = GetAvailableBatchQuads(quadIndexCount);

                var action = WgpuGridPlanAppend(
                    hasActive,
                    sameKey,
                    activeBatchQuads,
                    batchAvailableQuads,
                    quadsRemaining,
                    MaxBatchQuads,
                    out var takeQuads);

                if (action == WgpuGridAppendAction.Flush)
                {
                    FlushBatchQueue();
                    _wgpuGridBatchIndex = -1;
                    continue;
                }

                var takeVertices = takeQuads * vertexStride;
                var takeIndices = takeQuads * quadIndexCount;
                var vertexStart = BatchVertexIndex;
                var indexStart = BatchIndexIndex;

                vertices.AsSpan(sourceQuad * vertexStride, takeVertices)
                    .CopyTo(BatchVertexData.AsSpan(vertexStart, takeVertices));

                var sourceIndexStart = sourceQuad * quadIndexCount;
                var sourceVertexStart = sourceQuad * vertexStride;
                RebaseIndicesSimd(
                    indices.AsSpan(sourceIndexStart, takeIndices),
                    BatchIndexData.AsSpan(indexStart, takeIndices),
                    sourceVertexStart,
                    vertexStart);

                BatchVertexIndex += takeVertices;
                BatchIndexIndex += takeIndices;

                if (action == WgpuGridAppendAction.ExtendActive)
                {
                    ref var activeCommand = ref _queuedRenderCommands[_wgpuGridBatchIndex];
                    activeCommand.DrawBatch.Count += takeIndices;
                }
                else
                {
                    ref var command = ref AllocRenderCommand(RenderCommandType.DrawBatch);
                    command.DrawBatch.Indexed = true;
                    command.DrawBatch.StartIndex = indexStart;
                    command.DrawBatch.Count = takeIndices;
                    command.DrawBatch.PrimitiveType = primitiveType;
                    command.DrawBatch.TextureId = textureId;
                    command.DrawBatch.ShaderInstance = _defaultShader.Handle;
                    command.DrawBatch.ModelMatrix = matrix;
                    command.DrawBatch.ScreenUvRect = _queuedScreenUvRect;

                    _wgpuGridBatchIndex = _queuedRenderCommands.Count - 1;
                    _wgpuGridBatchTextureId = textureId;
                    _wgpuGridBatchShaderInstance = _defaultShader.Handle;
                    _wgpuGridBatchMatrix = matrix;
                    _wgpuGridBatchScreenUvRect = _queuedScreenUvRect;

                    _debugStats.LastGLDrawCalls += 1;
                }

                sourceQuad += takeQuads;
                quadsRemaining -= takeQuads;
            }
        }
    }
}
