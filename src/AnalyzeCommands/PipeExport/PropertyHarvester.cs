using System.Collections;
using System.Reflection;
using Autodesk.AutoCAD.DatabaseServices;

namespace AnalyzeCommands.PipeExport;

/// <summary>
/// Reads "everything" off a Civil 3D part using reflection, so new or unfamiliar
/// properties are exported without us listing them by hand.
/// </summary>
/// <remarks>
/// EDU: Reflection is .NET's way of inspecting a type at run time: listing its
/// properties, reading them by name, calling methods by name. It's slower than normal
/// code and the compiler can't check it, which is why it's used here only for the
/// bulk dump. The values the command calculates with use normal typed properties.
/// </remarks>
public static class PropertyHarvester
{
    // Names containing any of these are location data and are never exported
    // (Jade's rule: no northing/easting, no stations or offsets).
    private static readonly string[] LocationWords =
    {
        "Northing", "Easting", "Location", "Position", "Station", "Offset",
        "Coordinate", "Latitude", "Longitude", "Point",
    };

    // Internal Civil 3D bookkeeping flags: present on every part, never useful in a report.
    private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
    {
        "IsCWSReferenceObject", "IsCWSSourceObject", "IsReadOnlyReferenceObject", "IsReferenceObject",
        "IsReferenceStale", "IsReferenceSubObject", "IsReferenceValid", "IsUsed",
        "FingerPrint", "ShowToolTip", "Folder", "Domain", "PartDef",
        "ProfileViewPart", "SectionViewPart",
    };

    /// <summary>Simple value types we can put straight into a cell.</summary>
    private static bool IsScalar(Type t) =>
        t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime);

    /// <summary>
    /// Add every readable, non-location Civil 3D property of <paramref name="obj"/>
    /// to the row. ObjectId properties (StartStructureId, StyleId...) are turned into
    /// the referenced object's name.
    /// </summary>
    public static void AddProperties(ExportRow row, DBObject obj, Transaction tr, ISet<string> skip)
    {
        // EDU: BindingFlags pick which members GetProperties returns: here public,
        // non-static ones (static properties belong to the type, not this object).
        foreach (var prop in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0) continue; // skip indexers like this[int]
            // Only properties Civil 3D defines. The AutoCAD Entity base adds dozens
            // of display settings (color, linetype, transparency...) that are noise here.
            if (prop.DeclaringType?.Namespace?.StartsWith("Autodesk.Civil", StringComparison.Ordinal) != true) continue;
            if (skip.Contains(prop.Name) || Noise.Contains(prop.Name) || IsLocation(prop.Name)) continue;

            var type = prop.PropertyType;
            bool isId = type == typeof(ObjectId);
            if (!isId && !IsScalar(type)) continue; // points, vectors, collections, etc.

            object? value;
            try
            {
                value = prop.GetValue(obj);
            }
            catch
            {
                // EDU: Some Civil 3D getters throw when a value doesn't apply (cover with no
                // reference surface, for example). A failed property becomes a blank cell
                // instead of stopping the whole export.
                continue;
            }

            if (isId)
            {
                string column = prop.Name.EndsWith("Id", StringComparison.Ordinal) ? prop.Name[..^2] : prop.Name;
                if (IsLocation(column)) continue;
                row.Set(ColumnGroup.Property, column, NameOf((ObjectId)value!, tr));
            }
            else
            {
                row.Set(ColumnGroup.Property, prop.Name, type.IsEnum ? value?.ToString() : value);
            }
        }
    }

    /// <summary>
    /// Add the catalog part data fields (the same list as the Part Properties tab in Civil 3D).
    /// Done by reflection so it works on gravity and pressure parts alike;
    /// parts without part data are skipped quietly.
    /// </summary>
    public static void AddPartData(ExportRow row, DBObject obj)
    {
        try
        {
            // Gravity parts: Part.PartData returns a PartDataRecord, and
            // PartDataRecord.GetAllDataFields() returns its PartDataField[].
            object? record = obj.GetType().GetProperty("PartData")?.GetValue(obj);
            if (record == null) return;
            if (record.GetType().GetMethod("GetAllDataFields", Type.EmptyTypes)?.Invoke(record, null) is not IEnumerable fields) return;

            foreach (var field in fields)
            {
                if (field == null) continue;
                string? description = ReadString(field, "Description");
                string? name = ReadString(field, "Name");
                string label = !string.IsNullOrWhiteSpace(description) ? description! : name ?? "?";
                if (IsLocation(label)) continue;

                object? value = field.GetType().GetProperty("Value")?.GetValue(field);
                row.Set(ColumnGroup.PartData, "Part Data: " + label, value is null || IsScalar(value.GetType()) ? value : value.ToString());
            }
        }
        catch
        {
            // Part data isn't essential to the export; leave those columns blank.
        }
    }

    /// <summary>Read a double property by name, or null if it isn't there or throws.</summary>
    public static double? TryGetDouble(object obj, string propertyName)
    {
        try
        {
            object? v = obj.GetType().GetProperty(propertyName)?.GetValue(obj);
            return v is null ? null : Convert.ToDouble(v);
        }
        catch { return null; }
    }

    /// <summary>Read a property of any type by name, or default if it isn't there or throws.</summary>
    public static T? TryGet<T>(object obj, string propertyName)
    {
        try
        {
            // EDU: "is T t" both checks the type and casts in one step (pattern matching).
            return obj.GetType().GetProperty(propertyName)?.GetValue(obj) is T t ? t : default;
        }
        catch { return default; }
    }

    /// <summary>The Name of whatever an ObjectId points to (structure, style, surface...).</summary>
    public static string? NameOf(ObjectId id, Transaction tr)
    {
        if (id.IsNull || !id.IsValid || id.IsErased) return null;
        try
        {
            var o = tr.GetObject(id, OpenMode.ForRead, false);
            return ReadString(o, "Name") ?? o.GetType().Name;
        }
        catch { return null; }
    }

    private static string? ReadString(object o, string propertyName)
    {
        try { return o.GetType().GetProperty(propertyName)?.GetValue(o) as string; }
        catch { return null; }
    }

    private static bool IsLocation(string name) =>
        LocationWords.Any(w => name.Contains(w, StringComparison.Ordinal));
}
