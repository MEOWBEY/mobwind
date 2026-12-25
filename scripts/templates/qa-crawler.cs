// Universal Unity Pipeline Play Mode QA Crawler template (run via `unity command script eval --file qa-crawler.cs --timeout 180`).
// Customize `popupNames`, `tabNames`, `sidebarContains`, and `testLevels` per project.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

string reportPath = Path.Combine(Directory.GetCurrentDirectory(), "qa_crawler_report.txt");
var sb = new StringBuilder();
var errors = new Dictionary<string, (int count, string step, string msg, string stack)>();
var steps = new List<string>();
string currentStep = "Boot";

void OnLog(string cond, string stack, LogType type)
{
    if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
    string head = (cond ?? "").Split('\n')[0];
    if (head.Length > 240) head = head.Substring(0, 240);
    string frame = (stack ?? "").Split('\n').Select(l => l.Trim())
        .FirstOrDefault(l => l.Length > 0 && !l.StartsWith("UnityEngine.Debug:") && !l.StartsWith("UnityEngine.Logger:")) ?? "";
    string key = $"{head} || {frame}";
    lock (errors)
    {
        if (errors.TryGetValue(key, out var cur))
            errors[key] = (cur.count + 1, cur.step, head, stack ?? "");
        else
            errors[key] = (1, currentStep, head, stack ?? "");
    }
}

Application.logMessageReceived += OnLog;
try
{
    if (!Application.isPlaying) return "ERROR: Enter Play Mode first.";
    await Task.Delay(2500);
    steps.Add($"[Boot] scene={SceneManager.GetActiveScene().name}, frame={Time.frameCount}");

    // Sweep visible safe buttons (tabs, settings, shop, events, profile)
    var buttons = UnityEngine.Object.FindObjectsByType<Button>(FindObjectsInactive.Exclude)
        .Where(b => b != null && b.interactable && b.gameObject.activeInHierarchy)
        .Where(b => {
            string n = b.name.ToLowerInvariant();
            if (n.Contains("quit") || n.Contains("exit") || n.Contains("delete") || n.Contains("buy") || n.Contains("purchase") || n.Contains("terms") || n.Contains("privacy")) return false;
            return n.Contains("tab") || n.Contains("setting") || n.Contains("shop") || n.Contains("daily") || n.Contains("profile") || n.Contains("sidebar") || n.Contains("offer");
        })
        .Take(25).ToList();

    foreach (var b in buttons)
    {
        if (b == null || !b.gameObject.activeInHierarchy || !b.interactable) continue;
        currentStep = $"Click_{b.name}";
        int be; lock (errors) { be = errors.Values.Sum(v => v.count); }
        try { b.onClick.Invoke(); } catch (Exception ex) { OnLog(ex.ToString(), ex.StackTrace, LogType.Exception); }
        await Task.Delay(700);
        int ae; lock (errors) { ae = errors.Values.Sum(v => v.count); }
        steps.Add($"[Click] {b.name}: +{ae - be} errs");
    }
}
finally
{
    Application.logMessageReceived -= OnLog;
}

sb.AppendLine($"=== QA CRAWLER REPORT ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
foreach (var s in steps) sb.AppendLine(s);
sb.AppendLine($"\n--- UNIQUE ERRORS ({errors.Count}) ---");
foreach (var kv in errors.OrderByDescending(x => x.Value.count))
{
    var v = kv.Value;
    sb.AppendLine($"\n[{v.count}x] ({v.step}) {v.msg}");
    sb.AppendLine("  " + string.Join("\n  ", v.stack.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(4)));
}
File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
return $"DONE: {errors.Count} unique errors, total={errors.Values.Sum(v => v.count)}. Saved to {reportPath}";
