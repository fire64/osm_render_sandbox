using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace GodotOsmRender;

/// <summary>
/// Ф17.11 (v0.96, M6 «Песочница»): сейв города/игрока — JSON v1.
/// Состав: версия, время суток (часы), погода, розыск, кошелёк/банк,
/// позиция (камера или агент), лента города (последние события).
/// GOR_SAVE=1 — запись через GOR_SAVE_AT_SEC сек; GOR_LOAD=1|путь —
/// восстановление до построения неба/города.
/// </summary>
public sealed record SaveDataV1(
    int Version,
    double Hours,
    string Weather,
    int Wanted,
    float Wallet,
    float Bank,
    float Px,
    float Pz,
    float Yaw,
    string[] Ticker);

public static class SaveGame
{
    public const int Version = 1;

    /// <summary>Путь сейва: GOR_SAVE_PATH или savegames/save1.json.</summary>
    public static string ResolvePath() =>
        Environment.GetEnvironmentVariable("GOR_SAVE_PATH") is { Length: > 0 } p
            ? p
            : "savegames/save1.json";

    /// <summary>Минимальное JSON-экранирование строки (BCL без EscapeString).</summary>
    private static string EscapeJson(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length + 8);
        foreach (char c in s)
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        return sb.ToString();
    }

    /// <summary>Сборка JSON вручную — детерминированный формат (Invariant).</summary>
    public static string ToJson(SaveDataV1 d)
    {
        string tick = string.Join(",", Array.ConvertAll(d.Ticker,
            t => "\"" + EscapeJson(t ?? "") + "\""));
        return "{" +
               $"\"version\":{d.Version}," +
               $"\"hours\":{d.Hours.ToString("F4", CultureInfo.InvariantCulture)}," +
               $"\"weather\":\"{EscapeJson(d.Weather ?? "clear")}\"," +
               $"\"wanted\":{d.Wanted}," +
               $"\"wallet\":{d.Wallet.ToString("F2", CultureInfo.InvariantCulture)}," +
               $"\"bank\":{d.Bank.ToString("F2", CultureInfo.InvariantCulture)}," +
               $"\"px\":{d.Px.ToString("F2", CultureInfo.InvariantCulture)}," +
               $"\"pz\":{d.Pz.ToString("F2", CultureInfo.InvariantCulture)}," +
               $"\"yaw\":{d.Yaw.ToString("F2", CultureInfo.InvariantCulture)}," +
               $"\"ticker\":[{tick}]" +
               "}";
    }

    /// <summary>Разбор JSON v1: false при мусоре/чужой версии/пропусках полей.</summary>
    public static bool TryParse(string json, out SaveDataV1 d)
    {
        d = new SaveDataV1(Version, 12.0, "clear", 0, 0f, 0f, 0f, 0f, 0f, Array.Empty<string>());
        try
        {
            using var doc = JsonDocument.Parse(json ?? "");
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return false;
            if (!r.TryGetProperty("version", out var v) || v.GetInt32() != Version) return false;
            if (!r.TryGetProperty("hours", out var h)) return false;
            if (!r.TryGetProperty("weather", out var w)) return false;
            if (!r.TryGetProperty("wanted", out var wd)) return false;
            if (!r.TryGetProperty("wallet", out var wa)) return false;
            if (!r.TryGetProperty("bank", out var ba)) return false;
            if (!r.TryGetProperty("px", out var px)) return false;
            if (!r.TryGetProperty("pz", out var pz)) return false;
            if (!r.TryGetProperty("yaw", out var yw)) return false;
            if (!r.TryGetProperty("ticker", out var tk) || tk.ValueKind != JsonValueKind.Array) return false;

            var ticks = new List<string>();
            foreach (var it in tk.EnumerateArray())
                ticks.Add(it.GetString() ?? "");

            d = new SaveDataV1(Version, h.GetDouble(), w.GetString() ?? "clear",
                wd.GetInt32(), (float)wa.GetDouble(), (float)ba.GetDouble(),
                (float)px.GetDouble(), (float)pz.GetDouble(), (float)yw.GetDouble(),
                ticks.ToArray());
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Запись в файл (каталог создаётся). Ошибка — false + причина в out.</summary>
    public static bool Write(string path, SaveDataV1 d, out string error)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, ToJson(d));
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Чтение файла + разбор. false при отсутствии/мусоре.</summary>
    public static bool Read(string path, out SaveDataV1 d)
    {
        d = new SaveDataV1(Version, 12.0, "clear", 0, 0f, 0f, 0f, 0f, 0f, Array.Empty<string>());
        try
        {
            if (!File.Exists(path)) return false;
            return TryParse(File.ReadAllText(path), out d);
        }
        catch
        {
            return false;
        }
    }
}
