namespace CityGmlElements.Quality;

using System.Text;

public enum ValidationStatus : byte { NotValidated, Valid, Invalid, Failed }
public enum QualitySeverity : byte { Information, Warning, Error }
public enum QualityStage : byte { Import, Validation, Healing, Export }
public enum GeometryTargetKind : byte { CityModel, Building, BuildingPart, Surface, SurfaceGeometry, PosList, Point, Edge, Solid }
public enum RepairOutcome : byte { Applied, Skipped, Failed }

public sealed record QualityParameter(string Name, string Value);

public sealed record GeometryTarget(GeometryTargetKind Kind, string? GmlId = null,
    int SurfaceIndex = -1, int GeometryIndex = -1, int PosListIndex = -1, int ElementIndex = -1);

public sealed record QualityIssue(string Code, QualitySeverity Severity, QualityStage Stage,
    GeometryTarget Target, QualityParameter[] Parameters)
{
    /// <summary>Menschenlesbare, stabile Kurzform fuer Konsolenausgabe und die redundante Logspalte.
    /// Die strukturierten Spalten der QualityIssues-Tabelle bleiben die massgebliche Quelle.</summary>
    public string ToLogString()
    {
        var builder = new StringBuilder(Code.Length + 64);
        builder.Append(Code).Append(" [").Append(Severity).Append(", ").Append(Stage)
            .Append(", ").Append(Target.Kind);
        if (!string.IsNullOrEmpty(Target.GmlId))
            builder.Append(':').Append(Target.GmlId);
        AppendIndex(builder, "surface", Target.SurfaceIndex);
        AppendIndex(builder, "geometry", Target.GeometryIndex);
        AppendIndex(builder, "posList", Target.PosListIndex);
        AppendIndex(builder, "element", Target.ElementIndex);
        for (int i = 0; i < Parameters.Length; i++)
        {
            builder.Append(i == 0 ? "; " : ", ");
            builder.Append(Parameters[i].Name).Append('=').Append(Parameters[i].Value);
        }
        return builder.Append(']').ToString();

        static void AppendIndex(StringBuilder target, string name, int value)
        {
            if (value >= 0) target.Append(',').Append(name).Append('=').Append(value);
        }
    }
}

public sealed record RepairAction(string Code, RepairOutcome Outcome, QualityStage Stage,
    GeometryTarget Target, string[] ResolvedIssueCodes, QualityParameter[] Parameters)
{
    public string ToLogString()
    {
        var builder = new StringBuilder(Code.Length + 64);
        builder.Append(Code).Append(" [").Append(Outcome).Append(", ").Append(Stage)
            .Append(", ").Append(Target.Kind);
        if (!string.IsNullOrEmpty(Target.GmlId))
            builder.Append(':').Append(Target.GmlId);
        if (Target.SurfaceIndex >= 0) builder.Append(",surface=").Append(Target.SurfaceIndex);
        if (Target.GeometryIndex >= 0) builder.Append(",geometry=").Append(Target.GeometryIndex);
        if (Target.PosListIndex >= 0) builder.Append(",posList=").Append(Target.PosListIndex);
        if (Target.ElementIndex >= 0) builder.Append(",element=").Append(Target.ElementIndex);
        if (ResolvedIssueCodes.Length != 0)
            builder.Append("; resolves=").AppendJoin(',', ResolvedIssueCodes);
        for (int i = 0; i < Parameters.Length; i++)
        {
            builder.Append(ResolvedIssueCodes.Length == 0 && i == 0 ? "; " : ", ");
            builder.Append(Parameters[i].Name).Append('=').Append(Parameters[i].Value);
        }
        return builder.Append(']').ToString();
    }
}

/// <summary>Versionsneutrales Qualitätsresultat nach dem Grundmodell der CityGML Quality ADE.</summary>
public sealed record QualityResult(ValidationStatus Status, QualityIssue[] Issues, RepairAction[] Repairs)
{
    public static QualityResult Valid { get; } = new(ValidationStatus.Valid, [], []);
    public static QualityResult Invalid { get; } = new(ValidationStatus.Invalid, [], []);
    public static QualityResult NotValidated { get; } = new(ValidationStatus.NotValidated, [], []);

    public bool IsValid => Status == ValidationStatus.Valid
        && !Issues.Any(static issue => issue.Severity == QualitySeverity.Error);

    public string ToLogString()
    {
        if (Issues.Length == 0 && Repairs.Length == 0)
            return Status is ValidationStatus.Valid or ValidationStatus.NotValidated
                ? string.Empty
                : Status.ToString();
        var entries = new string[Issues.Length + Repairs.Length];
        int index = 0;
        foreach (var issue in Issues) entries[index++] = issue.ToLogString();
        foreach (var repair in Repairs) entries[index++] = repair.ToLogString();
        return string.Join(" | ", entries);
    }

    /// <summary>
    /// Kurzfassung für die redundante <c>Log</c>-Textspalte (Surfaces/SurfaceGeometries/PosLists/
    /// BuildingParts, siehe <see cref="WriteSqlite"/>): NUR die Code-Bezeichnungen, kein
    /// Severity/Stage/Target/Parameter-Rendering. Die vollständigen Angaben stehen bereits strukturiert
    /// (und durchsuchbar) in den <c>QualityIssues</c>-/<c>RepairActions</c>-Tabellen -- diese Spalte
    /// dient nur dem schnellen visuellen Überblick beim Durchsehen einzelner Zeilen, nicht der Analyse,
    /// und soll deshalb keine Parameter-Serialisierung wiederholen, die dort bereits vollständig liegt.
    /// <see cref="ToLogString"/> bleibt für Konsolenausgabe und Tests die ausführliche Variante.
    /// </summary>
    public string ToShortLogString()
    {
        if (Issues.Length == 0 && Repairs.Length == 0)
            return Status is ValidationStatus.Valid or ValidationStatus.NotValidated
                ? string.Empty
                : Status.ToString();
        var codes = new string[Issues.Length + Repairs.Length];
        int index = 0;
        foreach (var issue in Issues) codes[index++] = issue.Code;
        foreach (var repair in Repairs) codes[index++] = repair.Code;
        return string.Join(", ", codes);
    }
}

public static class QualityCodes
{
    public const string XmlInvalidPosList = "GE_XML_INVALID_POSLIST";
    // Ring-Ebene: benannt exakt nach der CityGML Quality ADE-/val3dity-Taxonomie (101, 103), damit
    // externe Auswertungen die Standardcodes wiedererkennen. Frühere projekteigene Namen waren
    // GE_PL_TOO_FEW_POINTS/GE_PL_NOT_CLOSED ("PL" = PosList).
    public const string PosListTooFewPoints = "GE_R_TOO_FEW_POINTS";
    public const string PosListNotClosed = "GE_R_NOT_CLOSED";
    public const string PosListClosureAdjusted = "RE_PL_CLOSURE_ADJUSTED";
    public const string GeometryMissingExterior = "GE_G_MISSING_EXTERIOR_POSLIST";
    public const string GeometryInvalidPosList = "GE_G_INVALID_POSLIST";
    public const string SurfaceNoValidGeometry = "GE_S_NO_VALID_GEOMETRY";
    public const string SurfaceInvalidGeometry = "GE_S_INVALID_GEOMETRY";
    public const string SurfaceMultipleGeometriesIgnored = "GE_S_MULTIPLE_GEOMETRIES_IGNORED";
    public const string BuildingPartNoValidSurfaces = "GE_BP_NO_VALID_SURFACES";
    public const string BuildingPartMissingGround = "SE_BP_MISSING_GROUND_SURFACE";
    public const string BuildingPartMissingRoof = "SE_BP_MISSING_ROOF_SURFACE";
    public const string BuildingPartTooFewWalls = "SE_BP_TOO_FEW_WALL_SURFACES";
    public const string MissingGmlId = "SE_ATTRIBUTE_MISSING_GML_ID";
    public const string GeneratedGmlId = "RE_ATTRIBUTE_GENERATED_GML_ID";
    public const string HealingFailed = "GE_BP_HEALING_FAILED";
    public const string BuildingContainsInvalidParts = "GE_B_INVALID_BUILDING_PARTS";
    public const string SurfacesChanged = "RE_BP_SURFACES_CHANGED";

    // Standardisierte Geometrie-Fehlercodes nach der CityGML Quality ADE-/val3dity-Taxonomie.
    // Diese Issues werden ZUSÄTZLICH zum generischen GE_BP_HEALING_FAILED-Wrapper emittiert (der
    // bleibt für Konsole/Metrics/Abwärtskompatibilität maßgeblich, sein "reason"-Parameter trägt
    // weiterhin die interne Fehlerursache) und tragen die maschinell klassifizierbare Standard-
    // Fehlerklasse samt fallspezifischer Parameter (z. B. Kantenposition, Abstand, Overlap-Muster).
    /// <summary>val3dity 203: Polygon verletzt den Maximalabstand zu jeder Ebene.</summary>
    public const string PolygonNonPlanarDistance = "GE_P_NON_PLANAR_POLYGON_DISTANCE_PLANE";
    /// <summary>val3dity 302: Hülle nicht geschlossen (offene Randkante).</summary>
    public const string ShellNotClosed = "GE_S_NOT_CLOSED";
    /// <summary>val3dity 303: Kante mit mehr als zwei anliegenden Flächen.</summary>
    public const string ShellNonManifoldEdge = "GE_S_NON_MANIFOLD_EDGE";
    /// <summary>val3dity 307: mindestens eine Fläche ist inkonsistent zur Hülle orientiert.</summary>
    public const string ShellPolygonWrongOrientation = "GE_S_POLYGON_WRONG_ORIENTATION";
    /// <summary>val3dity 601: zwei BuildingParts/Solid-Komponenten überlappen sich räumlich.</summary>
    public const string BuildingPartsOverlap = "GE_SO_BUILDINGPARTS_OVERLAP";

    // Heilungsdokumentation auf dem Erfolgspfad (Quality ADE-Integration Stufe B). Die ADE selbst
    // normiert keine Reparatur-Taxonomie -- diese RE_*-Codes sind die projekteigene, ADE-konsistente
    // Erweiterung. Granularitätsregel (siehe README.md, "Ausgabe"): surface-identitätsrelevante
    // Ereignisse als
    // EINZELNE RepairActions an der betroffenen Surface (durch die Flächenanzahl beschränkt),
    // Massenoperationen nur als AGGREGIERTE Zähler je Building -- sonst explodiert die Datenbank.
    /// <summary>Surface entstand durch Verschmelzen koplanarer Nachbarn; Parameter `absorbed` nennt die aufgegangenen Flächen.</summary>
    public const string SurfaceMergedNeighbors = "RE_S_MERGED";
    /// <summary>Ebenen-Zwang der Surface wurde in `CoordinateRepair` gelockert -- sie ist NICHT mehr als planar garantiert; Parameter `exportedAsTriangles` sagt, ob sie deshalb als TIN exportiert wurde.</summary>
    public const string SurfacePlaneRelaxed = "RE_S_PLANE_RELAXED";
    /// <summary>Neu erzeugte Surface für eine weitere, nicht zusammenhängende Komponente einer Ursprungs-Surface (Invariante 4); Parameter `originalSurface`.</summary>
    public const string SurfaceSplitComponent = "RE_S_SPLIT_COMPONENT";
    /// <summary>
    /// Ausnahme: Wall war vor CoordinateRepair klar nicht-planar und wurde in koplanare Patches
    /// zerlegt (nicht der Normalfall). Parameter: `reason=nonplanar-exception`, `maxResidual`,
    /// `patches`, optional `originalSurface`.
    /// </summary>
    public const string SurfaceWallPlaneSplit = "RE_S_WALL_PLANE_SPLIT";
    /// <summary>Synthetische Fläche, die ein echtes Loch im Solid schließt; Parameter `method` = plane|ear-clip.</summary>
    public const string SurfaceHoleFilled = "RE_S_HOLE_FILLED";
    /// <summary>Eine als Roof getaggte, aber tatsächlich vertikale Fläche wurde zu Wall umklassifiziert (physikalisch kann ein Dach nicht senkrecht sein); Parameter `from`, `to`.</summary>
    public const string SurfaceTypeReclassified = "RE_S_SURFACE_TYPE_RECLASSIFIED";
    /// <summary>Aggregat: Punkte mit echtem Abstand > 0 wurden per PointThreshold zu gemeinsamen Vertices verschmolzen (Lücken geschlossen); Parameter `gapVertices`, `maxDistance`. Bitidentische Duplikate (normale Ring-Eckpunkte) zählen nicht.</summary>
    public const string BuildingPointsDeduplicated = "RE_B_POINTS_DEDUPLICATED";
    /// <summary>Aggregat: kollineare Randvertices beim Boundary-Alignment eingefügt; Parameter `vertices`.</summary>
    public const string BuildingBoundaryAligned = "RE_B_BOUNDARY_ALIGNED";
    /// <summary>Aggregat: echte Löcher geschlossen; Parameter `viaPlane`, `viaEarClip` (zählt auch später wieder wegverschmolzene Lochflächen).</summary>
    public const string BuildingHolesFilled = "RE_B_HOLES_FILLED";
    /// <summary>Aggregat: entbehrliche kollineare Solidkanten-Vertices entfernt; Parameter `vertices`.</summary>
    public const string BuildingEdgesSimplified = "RE_B_EDGES_SIMPLIFIED";
    /// <summary>Aggregat: Endkoordinaten wurden über die reine Rasterrundung hinaus verschoben (Mehrebenen-Zwang); Parameter `vertices`, `maxShift`.</summary>
    public const string BuildingCoordinatesSnapped = "RE_B_COORDINATES_SNAPPED";
    /// <summary>Aggregat: eingebetteter Aufsatz (Schornstein) durchstieß das Trägerdach und wurde per Dachschnitt in ein Solid gemerged; Parameter `count`.</summary>
    public const string BuildingEmbeddedAppendageMerged = "RE_B_EMBEDDED_APPENDAGE_MERGED";
    /// <summary>Aggregat: volumetrisch vollständig im Träger liegendes Anbau-Solid entfernt; Parameter `count`.</summary>
    public const string BuildingEmbeddedAppendageRemoved = "RE_B_EMBEDDED_APPENDAGE_REMOVED";
}
