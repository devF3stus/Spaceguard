using System;
using System.Collections.Generic;
using System.Linq;

namespace ColdTurkeyRemovalUtility.Core.Models;

public class CategoryVerificationResult
{
    public string CategoryName { get; set; } = string.Empty;
    public bool IsClean { get; set; }
    public string Message { get; set; } = string.Empty;
    public List<VerifiedComponent> RemainingItems { get; set; } = new();
}

public class VerificationReport
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public bool IsCompletelyClean => CategoryResults.All(c => c.IsClean);

    public List<CategoryVerificationResult> CategoryResults { get; set; } = new();

    public CategoryVerificationResult InstallationFilesResult =>
        CategoryResults.FirstOrDefault(c => c.CategoryName == "Installation") ?? new();

    public CategoryVerificationResult ProcessesResult =>
        CategoryResults.FirstOrDefault(c => c.CategoryName == "Processes") ?? new();

    public CategoryVerificationResult ServicesResult =>
        CategoryResults.FirstOrDefault(c => c.CategoryName == "Services") ?? new();

    public CategoryVerificationResult ScheduledTasksResult =>
        CategoryResults.FirstOrDefault(c => c.CategoryName == "Scheduled Tasks") ?? new();

    public CategoryVerificationResult StartupResult =>
        CategoryResults.FirstOrDefault(c => c.CategoryName == "Startup / Persistence") ?? new();

    public CategoryVerificationResult BrowserResult =>
        CategoryResults.FirstOrDefault(c => c.CategoryName == "Browser Integration") ?? new();

    public List<VerifiedComponent> AllRemainingComponents =>
        CategoryResults.SelectMany(c => c.RemainingItems).ToList();
}
