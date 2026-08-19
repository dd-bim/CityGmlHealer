namespace CityGmlHealer.Mesh;

/// <summary>
/// Typsichere Handles für die fünf verschiedenen Identitäts-Arten, die im gesamten Healing-Kern
/// bisher als roher <c>int</c> durch die Signaturen liefen (Vertex, Halbkante, Dreieck, Fläche,
/// Originalpunkt) -- alle fünf sind, obwohl semantisch grundverschieden, für den Compiler bisher
/// derselbe Typ, sodass ein vertauschter Parameter (z. B. ein Dreiecksindex, wo ein Vertex erwartet
/// wird) klaglos kompiliert und erst zur Laufzeit auffällt.
///
/// Jeder Typ ist ein <c>readonly record struct</c> um genau ein <c>int</c> -- der JIT erzeugt dafür
/// identischen Code wie für ein rohes <c>int</c> (keine Laufzeitkosten, keine Allokation). Die
/// Konvertierung ID→int ist bewusst IMPLIZIT (jede bestehende <c>int</c>-basierte Hilfsstruktur --
/// <see cref="BitSet"/>, <c>Dictionary&lt;int, ...&gt;</c>, rohe Arrays -- funktioniert dadurch
/// unverändert mit einer ID als Argument), die Konvertierung int→ID dagegen bewusst EXPLIZIT: jede
/// Stelle, die aus einem rohen <c>int</c> eine neue ID konstruiert, ist damit eine bewusste,
/// review-pflichtige Entscheidung statt einer stillen Übernahme. Arithmetik (<c>*3</c>, <c>/3</c>,
/// <c>%3</c>) auf einer ID ist absichtlich NICHT über Operatoren erlaubt -- sie muss über die
/// benannten Methoden (<see cref="TriangleId.Edge"/>, <see cref="HalfEdgeId.Triangle"/>,
/// <see cref="HalfEdgeId.Corner"/>) laufen, damit eine Indexberechnung immer an einer benannten,
/// auffindbaren Stelle steht statt verstreut als rohe Offset-Rechnung.
/// </summary>
public readonly record struct VertexId(int Value)
{
    /// <summary>Sentinel für den unendlichen Außenbereich/ein Polygonloch -- entspricht <see cref="SolidMesh.GhostVertex"/>.</summary>
    public static readonly VertexId Ghost = new(-1);

    public static implicit operator int(VertexId id) => id.Value;
    public static explicit operator VertexId(int value) => new(value);

    public bool IsGhost => Value == Ghost.Value;

    /// <summary>Explizit statt compiler-generiert: diese IDs sind Schlüssel in den heissesten
    /// Dictionaries der Pipeline (Rasterpunkt-/Inzidenz-Nachschlag je eingefuegtem Punkt). Die
    /// Identitaetsfunktion ist optimal und macht die Kosten unabhaengig davon, wie gut der JIT den
    /// generierten <c>EqualityComparer&lt;int&gt;.Default</c>-Pfad devirtualisiert.</summary>
    public override int GetHashCode() => Value;

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Index in <c>Building.Points</c>/<c>BuildingPart.Points</c> -- die unveränderte
/// Originalkoordinatenquelle. Bewusst ein eigener Typ, nicht <see cref="VertexId"/>: mehrere
/// Originalpunkte können auf dieselbe virtuelle <see cref="VertexId"/> verschmelzen (globale
/// Deduplizierung), die beiden Konzepte dürfen nie verwechselt werden.</summary>
public readonly record struct PointIndex(int Value)
{
    public static readonly PointIndex None = new(-1);

    public static implicit operator int(PointIndex id) => id.Value;
    public static explicit operator PointIndex(int value) => new(value);

    public bool HasValue => Value >= 0;

    /// <summary>Explizit statt compiler-generiert: diese IDs sind Schlüssel in den heissesten
    /// Dictionaries der Pipeline (Rasterpunkt-/Inzidenz-Nachschlag je eingefuegtem Punkt). Die
    /// Identitaetsfunktion ist optimal und macht die Kosten unabhaengig davon, wie gut der JIT den
    /// generierten <c>EqualityComparer&lt;int&gt;.Default</c>-Pfad devirtualisiert.</summary>
    public override int GetHashCode() => Value;

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Ein gerichteter Halbkantenindex (<c>Dreieck*3+Ecke</c>, „Ecke i" = Kante GEGENÜBER Ecke i,
/// siehe <see cref="SolidMesh"/>-Typ-Doku). Rein positionell -- ein Flip verschiebt eine Kante ggf.
/// auf einen anderen Slot.</summary>
public readonly record struct HalfEdgeId(int Value)
{
    public static readonly HalfEdgeId None = new(-1);

    public static implicit operator int(HalfEdgeId id) => id.Value;
    public static explicit operator HalfEdgeId(int value) => new(value);

    /// <summary>Das Dreieck, zu dem diese Halbkante gehört.</summary>
    public TriangleId Triangle => new(Value / 3);

    /// <summary>Die Ecke (0..2) innerhalb ihres Dreiecks.</summary>
    public int Corner => Value % 3;

    /// <summary>Die Halbkante an einer ANDEREN Ecke (0..2) DESSELBEN Dreiecks -- ersetzt das
    /// verbreitete rohe Idiom <c>baseEdge + corner</c> (<c>baseEdge</c> = Ecke&nbsp;0 eines
    /// Dreiecks) durch eine benannte, dreieckssichere Operation.</summary>
    public HalfEdgeId WithCorner(int corner) => Triangle.Edge(corner);

    /// <summary>Explizit statt compiler-generiert: diese IDs sind Schlüssel in den heissesten
    /// Dictionaries der Pipeline (Rasterpunkt-/Inzidenz-Nachschlag je eingefuegtem Punkt). Die
    /// Identitaetsfunktion ist optimal und macht die Kosten unabhaengig davon, wie gut der JIT den
    /// generierten <c>EqualityComparer&lt;int&gt;.Default</c>-Pfad devirtualisiert.</summary>
    public override int GetHashCode() => Value;

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Ein Dreiecks-Slot-Index in den gemeinsamen, solid-weiten Arrays von <see cref="SolidMesh"/>
/// (real oder Ghost, siehe <see cref="SolidMesh.IsGhostTriangle"/>).</summary>
public readonly record struct TriangleId(int Value)
{
    public static readonly TriangleId None = new(-1);

    public static implicit operator int(TriangleId id) => id.Value;
    public static explicit operator TriangleId(int value) => new(value);

    /// <summary>Die Halbkante an Ecke <paramref name="corner"/> (0..2) dieses Dreiecks.</summary>
    public HalfEdgeId Edge(int corner) => new((Value * 3) + corner);

    /// <summary>Explizit statt compiler-generiert: diese IDs sind Schlüssel in den heissesten
    /// Dictionaries der Pipeline (Rasterpunkt-/Inzidenz-Nachschlag je eingefuegtem Punkt). Die
    /// Identitaetsfunktion ist optimal und macht die Kosten unabhaengig davon, wie gut der JIT den
    /// generierten <c>EqualityComparer&lt;int&gt;.Default</c>-Pfad devirtualisiert.</summary>
    public override int GetHashCode() => Value;

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Index einer <see cref="SurfaceBlock"/> in <see cref="SolidMesh.Blocks"/> -- identisch mit
/// dem Wert in <see cref="SolidMesh.TriSurface"/> für die Dreiecke dieser Fläche.</summary>
public readonly record struct BlockId(int Value)
{
    /// <summary>Entspricht <see cref="SolidMesh.NoSurface"/> -- noch keinem Block zugeordnet.</summary>
    public static readonly BlockId None = new(-1);

    public static implicit operator int(BlockId id) => id.Value;
    public static explicit operator BlockId(int value) => new(value);

    public bool IsNone => Value == None.Value;

    /// <summary>Explizit statt compiler-generiert: diese IDs sind Schlüssel in den heissesten
    /// Dictionaries der Pipeline (Rasterpunkt-/Inzidenz-Nachschlag je eingefuegtem Punkt). Die
    /// Identitaetsfunktion ist optimal und macht die Kosten unabhaengig davon, wie gut der JIT den
    /// generierten <c>EqualityComparer&lt;int&gt;.Default</c>-Pfad devirtualisiert.</summary>
    public override int GetHashCode() => Value;

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
