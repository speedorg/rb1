using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Tuning tables (car handling, ragdoll, crowd/traffic levels) as flat structs. Values hot-apply from the console
/// (`tune <table>.<field> <value>`) and save to one flat JSON file (tuning.json next to the project / player),
/// loaded at world setup. Flat "Table.Field": number lines; no JSON library needed.
public static partial class TuningStore
{
    public static string Path => System.IO.Path.Combine(Application.isEditor ? Directory.GetCurrentDirectory() : Application.persistentDataPath, "tuning.json");
    [AutoStaticsCleanup]
    static Dictionary<string, float> s_Values;

    [NoAutoStaticsCleanup]
    public static readonly Type[] Tables = { typeof(VehicleHandling), typeof(RagdollTuning), typeof(GameTuning) };

    public static Type Table(string name)
    {
        foreach (var t in Tables) if (t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return t;
        return null;
    }

    static Dictionary<string, float> Values()
    {
        return s_Values ??= ReadValues(Path);
    }

    internal static Dictionary<string, float> ReadValues(string path)
    {
        var values = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return values;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim().TrimEnd(',');
            int c = line.IndexOf("\":", StringComparison.Ordinal);
            if (!line.StartsWith("\"") || c < 0) continue;
            var key = line.Substring(1, c - 1);
            if (float.TryParse(line.Substring(c + 2).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) values[key] = v;
        }
        return values;
    }

    /// Applies saved values for this table to t (fields not in the file keep their defaults).
    public static void Load<T>(ref T t) where T : struct => Apply(ref t, Values());

    internal static void Apply<T>(ref T t, Dictionary<string, float> values) where T : struct
    {
        object boxed = t;
        if (boxed is VehicleHandling handling && values.TryGetValue("VehicleHandling.Damper", out float legacyDamper))
        {
            handling.BumpDamperSlow = handling.ReboundDamperSlow = legacyDamper;
            boxed = handling;
        }
        foreach (var f in typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (typeof(T) == typeof(VehicleHandling) && f.Name == nameof(VehicleHandling.Model)) continue;
            if (values.TryGetValue(typeof(T).Name + "." + f.Name, out var v)) SetField(f, boxed, v);
        }
        t = (T)boxed;
    }

    public static bool SetField(FieldInfo f, object boxed, float v)
    {
        if (f.FieldType == typeof(float)) f.SetValue(boxed, v);
        else if (f.FieldType == typeof(int)) f.SetValue(boxed, (int)v);
        else if (f.FieldType == typeof(byte)) f.SetValue(boxed, (byte)v);
        else return false;
        return true;
    }

    public static void Remember(string table, string field, float v) => Values()[table + "." + field] = v;

    public static void Save() => WriteValues(Path, Values());

    internal static void WriteValues(string path, Dictionary<string, float> values)
    {
        var sb = new StringBuilder("{\n");
        int i = 0, n = values.Count;
        foreach (var kv in values)
            sb.Append("  \"").Append(kv.Key).Append("\": ").Append(kv.Value.ToString("R", CultureInfo.InvariantCulture)).Append(++i < n ? ",\n" : "\n");
        sb.Append("}\n");
        File.WriteAllText(path, sb.ToString());
    }

}
