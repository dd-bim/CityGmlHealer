using CityGMLBuildingPartHealer.Topology2D;
using CityGMLBuildingPartHealer.Topology2D.Core;

using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer;

public static class SurfaceBuilder
{

    #region Public build entry

    /// <summary>
    /// Converts one CityGML surface into the internal planar surface representation.
    /// </summary>
    internal static bool TryAddSurface(BuildingPartSolid buildingPartSolid, Surface surface)
    {
        ArgumentNullException.ThrowIfNull(buildingPartSolid);
        ArgumentNullException.ThrowIfNull(surface);

        if (surface.SurfaceErrors != SurfaceError.None)
        {
            buildingPartSolid.InvalidSurfaces.Add(surface);
            return false;
        }

        var ringOffsets = new List<int>(surface.RingCount + 1) { 0 };
        var vertices3d = new List<Vector256<double>>(surface.PointCount);

        int validPolygonCount = 0;
        var anchor = buildingPartSolid.Anchor;
        foreach (var polygon in surface.Polygons)
        {
            if (polygon.PolygonErrors != PolygonError.None)
            {
                continue;
            }

            bool isExterior = true;
            bool isPolygonValid = true;
            foreach (var ring in polygon.LinearRings)
            {
                if (ring.LinearRingErrors != LinearRingError.None || ring.Points.Length < 3)
                {
                    if (isExterior)
                    {
                        isPolygonValid = false;
                        break;
                    }

                    continue;
                }

                isExterior = false;
                foreach (var point in ring.Points)
                {
                    vertices3d.Add(point - anchor);
                }
                 ringOffsets.Add(vertices3d.Count);
            }

            if (isPolygonValid)
            {
                validPolygonCount++;
            }
        }

        SurfaceError surfaceErrors;
        if (validPolygonCount == 0)
        {
            surfaceErrors = SurfaceError.NoValidPolygons;
            goto Failed;
        }

        var planeKind = GetPlaneKind(surface.SurfaceType);
        var points3d = CollectionsMarshal.AsSpan(vertices3d);
        if (!TryCreatePlane(buildingPartSolid.Precision, planeKind, points3d, out var plane, out surfaceErrors) || plane is null)
        {
            goto Failed;
        }

        var points2d = plane.ProjectToLocal(points3d).AsSpan();
        int writePtr = 0; // Zeigt immer auf die nächste freie Stelle im Ziel-Array

        // OPTIMIERUNG 1: ArrayPool statt List<T>, um Heap-Allokationen zu vermeiden
        // Maximal werden points2d.Length Edges benötigt
        OrientedEdge[]? pooledEdges = ArrayPool<OrientedEdge>.Shared.Rent(points2d.Length);
        Span<OrientedEdge> boundaryEdges = pooledEdges.AsSpan(0, points2d.Length);
        int edgeCount = 0;

        // Bounds-Initialisierung für die Inline-Berechnung
        Vector128<double> min = Vector128.Create(double.MaxValue);
        Vector128<double> max = Vector128.Create(double.MinValue);
        bool hasValidPoints = false;

        try
        {
            for (var i = 0; i < ringOffsets.Count - 1; i++)
            {
                int origStart = ringOffsets[i];
                int origEnd = ringOffsets[i + 1];

                var source2d = points2d[origStart..origEnd];
                var target2d = points2d[writePtr..(writePtr + source2d.Length)];

                // OPTIMIERUNG 2: Wir übergeben min/max per 'ref' direkt in die Methode
                if (!PolygonPure2DCleaner.CleanPolygon2D(
                    buildingPartSolid.Precision,
                    source2d,
                    target2d,
                    ref min,
                    ref max,
                    ref hasValidPoints,
                    out int finalCount))
                {
                    if (i == 0)
                    {
                        surfaceErrors = SurfaceError.NoValidPolygons;
                        goto Failed;
                    }
                    continue; // Ein fehlerhaftes Loch wird übersprungen
                }

                // OPTIMIERUNG 3: Edges direkt im Span erzeugen (Vermeidung von List.Add-Overhead)
                for (int j = 0; j < finalCount - 1; j++)
                {
                    boundaryEdges[edgeCount++] = new OrientedEdge { Source = writePtr + j, Target = writePtr + j + 1 };
                }
                boundaryEdges[edgeCount++] = new OrientedEdge { Source = writePtr + finalCount - 1, Target = writePtr };

                writePtr += finalCount;
            }

            points2d = points2d[..writePtr];

            // TryGetBounds wurde komplett wegrationalisiert
            if (!hasValidPoints)
            {
                surfaceErrors = SurfaceError.NoValidPolygons;
                goto Failed;
            }

            // Wir schneiden den Edge-Span exakt auf die geschriebene Länge zu
            var validEdgesSpan = boundaryEdges[..edgeCount];

            if (!SurfaceCheck.TryCreatePolygonPatch(surface.GmlId, buildingPartSolid.Points.Count, buildingPartSolid.Precision, min, max, points2d,
                validEdgesSpan, // Übergabe direkt als Span
                out var outputPoints2d, out var surfaceContour, out surfaceErrors) || surfaceContour is null)
            {
                goto Failed;
            }
            var vertices = plane.ProjectToGlobal(outputPoints2d);
            buildingPartSolid.Points.AddRange(vertices);
            buildingPartSolid.SurfaceContours.Add(surfaceContour);
            buildingPartSolid.SurfaceTypes.Add(surface.SurfaceType);
            buildingPartSolid.SurfaceGmlIds.Add(surface.GmlId);
            buildingPartSolid.SurfaceAttributes.Add(surface.Attributes);
            buildingPartSolid.SurfaceErrors.Add(SurfaceError.None);
            buildingPartSolid.SurfaceCorrections.Add(surface.SurfaceCorrections);
            buildingPartSolid.SurfacePlanes.Add(plane);
            buildingPartSolid.SurfaceTriangleIndices.Add([]); // Wird später gefüllt, wenn die Dreiecksvermaschung stattfindet
        }
        finally
        {
            // Speicher sicher zurückgeben
            if (pooledEdges != null) ArrayPool<OrientedEdge>.Shared.Return(pooledEdges);
        }

        return true;
    Failed:
        buildingPartSolid.InvalidSurfaces.Add(surface with { SurfaceErrors = surfaceErrors, Polygons = [] });
        return false;
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Creates the best-fit plane for a surface based on its 3D points.
    /// </summary>
    private static bool TryCreatePlane(
        in Precision precision,
        PlaneKind planeKind,
        ReadOnlySpan<Vector256<double>> inputPoints3d,
        out IPlane? plane,
        out SurfaceError surfaceError)
    {
        if (inputPoints3d.Length < 3)
        {
            plane = null;
            surfaceError = SurfaceError.NotPlanar;
            return false;
        }
        var points3d = inputPoints3d.ToArray();
        if (!IPlane.TryCreate(planeKind, precision, points3d, out plane))
        {
            surfaceError = SurfaceError.NotPlanar;
            return false;
        }

        surfaceError = SurfaceError.None;
        return true;
    }



    /// <summary>
    /// Maps a surface type to the preferred plane kind for healing.
    /// </summary>
    private static PlaneKind GetPlaneKind(SurfaceType surfaceType)
        => surfaceType switch
        {
            SurfaceType.Ground => PlaneKind.Horizontal,
            SurfaceType.Wall => PlaneKind.Vertical,
            _ => PlaneKind.General
        };

 



    #endregion



}
