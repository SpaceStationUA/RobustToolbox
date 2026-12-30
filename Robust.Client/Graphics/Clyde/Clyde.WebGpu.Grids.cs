using System;
using System.Numerics;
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

            // Detach any active batch (for example from a previous grid overlay) before writing geometry.
            BreakBatch();

            while (quadsRemaining > 0)
            {
                var batchAvailableQuads = GetAvailableBatchQuads(quadIndexCount);
                if (batchAvailableQuads <= 0)
                {
                    FlushBatchQueue();
                    continue;
                }

                var takeQuads = Math.Min(quadsRemaining, batchAvailableQuads);
                var takeVertices = takeQuads * vertexStride;
                var takeIndices = takeQuads * quadIndexCount;
                var vertexStart = BatchVertexIndex;
                var indexStart = BatchIndexIndex;

                vertices.AsSpan(sourceQuad * vertexStride, takeVertices)
                    .CopyTo(BatchVertexData.AsSpan(vertexStart, takeVertices));

                var sourceIndexStart = sourceQuad * quadIndexCount;
                var sourceVertexStart = sourceQuad * vertexStride;
                for (var i = 0; i < takeIndices; i++)
                {
                    var index = indices[sourceIndexStart + i];
                    BatchIndexData[indexStart + i] = (ushort) (index - sourceVertexStart + vertexStart);
                }

                BatchVertexIndex += takeVertices;
                BatchIndexIndex += takeIndices;

                ref var command = ref AllocRenderCommand(RenderCommandType.DrawBatch);
                command.DrawBatch.Indexed = true;
                command.DrawBatch.StartIndex = indexStart;
                command.DrawBatch.Count = takeIndices;
                command.DrawBatch.PrimitiveType = primitiveType;
                command.DrawBatch.TextureId = textureId;
                command.DrawBatch.ShaderInstance = _defaultShader.Handle;
                command.DrawBatch.ModelMatrix = matrix;
                command.DrawBatch.ScreenUvRect = _queuedScreenUvRect;

                _debugStats.LastGLDrawCalls += 1;

                sourceQuad += takeQuads;
                quadsRemaining -= takeQuads;
            }
        }
    }
}
