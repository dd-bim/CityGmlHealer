using CityGmlElements.Elements;
using CityGmlGeometry;
using System;
using System.Collections.Generic;
using System.Runtime.Intrinsics;
using System.Text;

namespace CityGmlElements
{
    internal class BuildingAnchor
    {
        /// <summary>
        /// Vereinheitlicht das Koordinatensystem aller Teile EINES Buildings: jedes <see cref="BuildingPart"/>
        /// aus <paramref name="parts"/> trägt bis hierhin noch ABSOLUTE (unverschobene) Koordinaten
        /// (<see cref="CreateBuildingPart"/> lässt <see cref="BuildingPart.Anchor"/> bewusst auf
        /// <see cref="Vector256{Double}.Zero"/>). Bestimmt den gemeinsamen, auf
        /// <see cref="Precision.Decimals"/> gerundeten Anchor über die kombinierte BoundingBox, verschiebt
        /// jedes Teil dorthin und schreibt alle Punkte in EIN gemeinsames Backing-Array
        /// (<see cref="Building.Points"/>); jedes <see cref="BuildingPart.Points"/> wird eine
        /// kopierfreie Sicht (<see cref="ReadOnlyMemory{T}"/>) auf seinen Bereich darin.
        /// </summary>
        internal static (BuildingPart[] Parts, Vector256<double> Anchor, Vector256<double> Min,
            Vector256<double> Max, Vector256<double>[] Points, int[] PartPointOffsets)
            ApplyBuildingAnchor(in Precision precision, List<BuildingPart> parts)
        {
            var min = Vector256.Create(double.MaxValue);
            var max = Vector256.Create(double.MinValue);
            int totalPoints = 0;
            foreach (var part in parts)
            {
                totalPoints += part.Points.Length;
                if (part.Points.Length == 0) continue;
                min = Vector256.Min(min, part.Min);
                max = Vector256.Max(max, part.Max);
            }
            if (totalPoints == 0)
                min = max = Vector256<double>.Zero;

            var anchor = min + ((max - min) * 0.5);
            double scale = double.Exp10(precision.Decimals);
            anchor = Vector256.Round(anchor * scale) / scale;

            var points = new Vector256<double>[totalPoints];
            var offsets = new int[parts.Count + 1];
            var finalParts = new BuildingPart[parts.Count];
            int cursor = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                offsets[i] = cursor;
                var source = part.Points.Span;
                var destination = points.AsSpan(cursor, source.Length);
                for (int p = 0; p < source.Length; p++)
                    destination[p] = source[p] - anchor;
                finalParts[i] = part with
                {
                    Anchor = anchor,
                    Min = source.Length == 0 ? Vector256<double>.Zero : part.Min - anchor,
                    Max = source.Length == 0 ? Vector256<double>.Zero : part.Max - anchor,
                    Points = points.AsMemory(cursor, source.Length),
                };
                cursor += source.Length;
            }
            offsets[parts.Count] = cursor;
            return (finalParts, anchor, min - anchor, max - anchor, points, offsets);
        }
    }
}
