using System;
using System.IO;
using System.Text.Json;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Common;

namespace SpaceGuard.Core.Services;

public class LoggerService : ILoggerService
{
    private readonly string _logFilePath;
    private readonly string _auditJsonlPath;
    private readonly object _lock = new();

    public event Action<string>? OnLogMessage;

    public string LogFilePath => _logFilePath;
    public string AuditJsonlPath => _auditJsonlPath;

    public static string GetAuditJsonlPath(string logFilePath)
    {
        if (string.IsNullOrWhiteSpace(logFilePath))
            return string.Empty;

        string dir = Path.GetDirectoryName(logFilePath) ?? string.Empty;
        string file = Path.GetFileName(logFilePath);
        return string.Equals(file, Constants.LogFileName, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(dir, "audit-events.jsonl")
            : logFilePath + ".jsonl";
    }

    public LoggerService(string? customLogPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customLogPath))
        {
            _logFilePath = customLogPath;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appDir = Path.Combine(localAppData, Constants.LogFolder);
            try
            {
                if (!Directory.Exists(appDir))
                {
                    Directory.CreateDirectory(appDir);
                }
                _logFilePath = Path.Combine(appDir, Constants.LogFileName);
            }
            catch
            {
                _logFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Constants.LogFileName);
            }
        }

        _auditJsonlPath = GetAuditJsonlPath(_logFilePath);

        // Initialize log file with header if new
        try
        {
            lock (_lock)
            {
                string? dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                if (!File.Exists(_logFilePath))
                {
                    File.AppendAllText(_logFilePath, $"=== SpaceGuard Log Session Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}");
                }
            }
        }
        catch
        {
            // Ignore startup file creation errors
        }
    }

    public void LogInfo(string message) => WriteEntry("INFO", message);
    public void LogWarning(string message) => WriteEntry("WARN", message);

    public void LogError(string message, Exception? ex = null)
    {
        string fullMessage = ex == null ? message : $"{message} | Exception: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}";
        WriteEntry("ERROR", fullMessage);
    }

    public void LogAudit(string action, string target, string result, string details)
    {
        string auditMsg = $"[AUDIT] Action: {action} | Target: {target} | Result: {result} | Details: {details}";
        WriteEntry("AUDIT", auditMsg);

        (long sizeBytes, string category, string tier) = AuditLogReader.ParseDetailsMetadata(details);
        var entry = new AuditLogEntry(
            DateTime.UtcNow,
            action,
            target,
            sizeBytes,
            category,
            tier,
            result,
            details);

        try
        {
            string jsonLine = JsonSerializer.Serialize(entry);
            lock (_lock)
            {
                File.AppendAllText(_auditJsonlPath, jsonLine + Environment.NewLine);
            }
        }
        catch
        {
            // Never crash on audit JSONL write failure.
        }
    }

    private void WriteEntry(string level, string message)
    {
        string time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        string formatted = $"[{time}] [{level}] {message}";

        try
        {
            lock (_lock)
            {
                File.AppendAllText(_logFilePath, formatted + Environment.NewLine);
            }
        }
        catch
        {
            // Don't crash if logging encounters a write lock
        }

        try
        {
            OnLogMessage?.Invoke(formatted);
        }
        catch
        {
            // Listener error should not break logging
        }
    }
}
