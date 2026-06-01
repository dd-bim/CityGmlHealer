using CityGMLBuildingPartHealer.Topology2D;

using CityGmlElements.Elements;
using CityGmlElements.Errors;

using CityGmlGeometry;
using CityGmlGeometry.Plane;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

using static CityGmlGeometry.VectorExtensions;

namespace CityGMLBuildingPartHealer;

public static class SurfaceBuilder
{

    #region Public build entry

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
            bool isValid = true;
            foreach (var ring in polygon.LinearRings)
            {
                if (ring.LinearRingErrors != LinearRingError.None || ring.Points.Length < 3)
                {
                    if (isExterior)
                    {
                        isValid = false;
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

            if (isValid)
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
        int writePtr = 0; // Zeigt immer auf die nächste freie Speicherstelle im Ziel-Array
        var boundaryEdgesList = new List<OrientedEdge>(points2d.Length);

        for (var i = 0; i < ringOffsets.Count - 1; i++)
        {
            // Die originalen, unveränderten Indizes aus den CityGML-Offsets auslesen
            int origStart = ringOffsets[i];
            int origEnd = ringOffsets[i + 1];

            // Die Quell-Daten des aktuellen Rings als Slice isolieren
            var source2d = points2d[origStart..origEnd];
            var source3d = points3d[origStart..origEnd];

            // Wir schneiden den Ziel-Bereich direkt am aktuellen writePtr auf.
            // CleanPolygonContourExact liest aus source und schreibt in target!
            var target2d = points2d[writePtr..(writePtr + source2d.Length)];
            var target3d = points3d[writePtr..(writePtr + source3d.Length)];

            // Aufruf der angepassten Methode (muss source lesen und in target schreiben!)
            if (!CleanPolygonContourExact(buildingPartSolid.Precision, source2d, source3d, target2d, target3d, out int finalCount, out _))
            {
                if (i == 0)
                {
                    surfaceErrors = SurfaceError.NoValidPolygons;
                    goto Failed;
                }
                continue; // Ein fehlerhaftes Loch wird einfach übersprungen
            }

            // Indizes für das Dreiecksnetz aufbauen (basierend auf der tatsächlichen writePtr-Position)
            for (int j = 0; j < finalCount - 1; j++)
            {
                int idx0 = writePtr + j;
                int idx1 = writePtr + j + 1;
                boundaryEdgesList.Add(new OrientedEdge { Source = idx0, Target = idx1 });
            }
            // Ring schließen
            boundaryEdgesList.Add(new OrientedEdge { Source = writePtr + finalCount - 1, Target = writePtr });

            // Der Schreib-Zeiger rückt um die Anzahl der SCHLIESSLICH GÜLTIGEN Punkte vor
            writePtr += finalCount;
        }
        // Am Ende schneiden wir beide Spans hart auf die exakte Anzahl aller gültigen Punkte aller Ringe zu
        points2d = points2d[..writePtr];
        points3d = points3d[..writePtr];

        // Wenn die Anzahl der gültigen Punkte sich durch die Bereinigung geändert hat, müssen wir die Ebene neu berechnen und die 2D-Projektion aktualisieren
        if (vertices3d.Count != points3d.Length)
        {
            if (!TryCreatePlane(buildingPartSolid.Precision, planeKind, points3d, out plane, out surfaceErrors) || plane is null)
            {
                goto Failed;
            }
            points2d = plane.ProjectToLocal(points3d).AsSpan();
        }

        if (!TryGetBounds(points2d, out var min, out var max))
        {
            surfaceErrors = SurfaceError.NoValidPolygons;
            goto Failed;
        }

        if (!SurfaceCheck.TryCreatePolygonPatch(surface.GmlId, buildingPartSolid.Points.Count, buildingPartSolid.Precision, min, max, points2d,
            CollectionsMarshal.AsSpan(boundaryEdgesList),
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
        return true;
    Failed:
        buildingPartSolid.InvalidSurfaces.Add(surface with { SurfaceErrors = surfaceErrors, Polygons = [] });
        return false;
    }

    #endregion

    #region Helpers

    internal static bool TryGetBounds(
        ReadOnlySpan<Vector128<double>> points2d,
        out Vector128<double> min,
        out Vector128<double> max)
    {
        if (points2d.IsEmpty)
        {
            min = default;
            max = default;
            return false;
        }

        min = Vector128.Create(double.MaxValue);
        max = Vector128.Create(double.MinValue);
        foreach (var pt in points2d)
        {
            min = Vector128.Min(min, pt);
            max = Vector128.Max(max, pt);
        }

        return true;
    }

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



    private static PlaneKind GetPlaneKind(SurfaceType surfaceType)
        => surfaceType switch
        {
            SurfaceType.Ground => PlaneKind.Horizontal,
            SurfaceType.Wall => PlaneKind.Vertical,
            _ => PlaneKind.General
        };

 



    #endregion



}
