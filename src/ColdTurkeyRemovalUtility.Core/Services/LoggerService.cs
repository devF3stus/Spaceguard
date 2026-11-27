using System;
using System.IO;
using ColdTurkeyRemovalUtility.Core.Abstractions;
using ColdTurkeyRemovalUtility.Core.Common;

namespace ColdTurkeyRemovalUtility.Core.Services;

public class LoggerService : ILoggerService
{
    private readonly string _logFilePath;
    private readonly object _lock = new();

    public event Action<string>? OnLogMessage;

    public string LogFilePath => _logFilePath;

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

        // Initialize log file with header if new
        try
        {
            lock (_lock)
            {
                if (!File.Exists(_logFilePath))
                {
                    File.AppendAllText(_logFilePath, $"=== Cold Turkey Removal Utility Log Session Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss} ==={Environment.NewLine}");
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
