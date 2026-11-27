using System;

namespace ColdTurkeyRemovalUtility.Core.Abstractions;

public interface ILoggerService
{
    string LogFilePath { get; }
    void LogInfo(string message);
    void LogWarning(string message);
    void LogError(string message, Exception? ex = null);
    void LogAudit(string action, string target, string result, string details);
    event Action<string>? OnLogMessage;
}
