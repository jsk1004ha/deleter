using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ForceDeleter;

public class HistoryRecord
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public bool IsDirectory { get; set; }
    public TargetFileType FileType { get; set; }
    public int FileCount { get; set; } = 1;
    public long TotalSizeBytes { get; set; }
    public bool IsSuccessful { get; set; } = true;
    public bool IsDeleted { get; set; }
    public bool IsScheduled { get; set; }
    public SecureWipeReport SecureWipe { get; set; } = new();
    public string StatusText => SecureWipe.HasFailures
        ? (IsScheduled ? "On reboot; wipe failed" : IsDeleted ? "Deleted; wipe failed" : "Partial; wipe failed")
        : IsScheduled ? "On reboot" : IsSuccessful ? "Deleted" : "Partial";
    public string Details { get; set; } = "";

    internal void ApplyResult(DeleteResult result)
    {
        IsSuccessful = !result.HasWarnings;
        IsDeleted = result.Success;
        IsScheduled = result.ScheduledForReboot;
        SecureWipe = result.SecureWipe;
        Details = result.Message;
    }

    public static string FormatSize(long bytes)
    {
        double value = Math.Max(0L, bytes);
        int unit = 0;
        while (unit < SizeUnits.Length - 1 &&
               (value >= 1024.0 || Math.Round(value, 1, MidpointRounding.AwayFromZero) >= 1024.0))
        {
            value /= 1024.0;
            unit++;
        }
        double rounded = Math.Round(value, 1, MidpointRounding.AwayFromZero);
        return string.Concat(rounded.ToString("0.#", CultureInfo.InvariantCulture), " ", SizeUnits[unit]);
    }

    public static string ToCsv(IEnumerable<HistoryRecord> history)
    {
        static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        return "Timestamp,Name,Path,Status,Bytes,Details\r\n" +
            string.Join("\r\n", history.Select(h => string.Join(",",
                Quote(h.Timestamp.ToString("O")),
                Quote(h.Name),
                Quote(h.FullPath),
                Quote(h.StatusText),
                h.TotalSizeBytes.ToString(CultureInfo.InvariantCulture),
                Quote(h.Details))));
    }
}
