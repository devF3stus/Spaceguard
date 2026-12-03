using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SpaceGuard.Tests;

public sealed class XamlBindingAuditTests
{
    private static readonly Regex OneWayModeRegex = new(@"\bMode\s*=\s*OneWay\b", RegexOptions.Compiled);

    [Fact]
    public void ProgressBarValueBindings_MustExplicitlySpecifyOneWayMode()
    {
        List<string> violations = FindBindingViolations("ProgressBar", "Value");
        Assert.True(
            violations.Count == 0,
            "WPF ProgressBar.Value defaults to TwoWay and crashes on read-only ViewModel properties. Add Mode=OneWay to:\n"
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void RunTextBindings_MustExplicitlySpecifyOneWayMode()
    {
        List<string> violations = FindBindingViolations("Run", "Text");
        Assert.True(
            violations.Count == 0,
            "WPF Run.Text defaults to TwoWay and crashes on read-only/record properties. Add Mode=OneWay to:\n"
            + string.Join(Environment.NewLine, violations));
    }

    private static List<string> FindBindingViolations(string elementLocalName, string attributeName)
    {
        string viewsDirectory = ResolveViewsDirectory();
        var violations = new List<string>();

        foreach (string file in Directory.EnumerateFiles(viewsDirectory, "*.xaml", SearchOption.AllDirectories))
        {
            XDocument doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (XElement element in doc.Descendants())
            {
                if (!string.Equals(element.Name.LocalName, elementLocalName, StringComparison.Ordinal))
                    continue;

                XAttribute? attr = element.Attribute(attributeName);
                if (attr is null)
                    continue;

                string value = attr.Value;
                if (!value.Contains("{Binding", StringComparison.Ordinal))
                    continue;

                if (!OneWayModeRegex.IsMatch(value))
                {
                    int line = (attr as IXmlLineInfo)?.LineNumber ?? 0;
                    string relativePath = Path.GetRelativePath(viewsDirectory, file);
                    violations.Add($"{relativePath}:{line} -> {elementLocalName}.{attributeName}=\"{value}\"");
                }
            }
        }

        return violations;
    }

    private static string ResolveViewsDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string solutionPath = Path.Combine(dir.FullName, "SpaceGuard.slnx");
            if (File.Exists(solutionPath))
            {
                string viewsDir = Path.Combine(dir.FullName, "src", "SpaceGuard.UI", "Views");
                if (Directory.Exists(viewsDir))
                    return viewsDir;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate SpaceGuard.slnx and src/SpaceGuard.UI/Views.");
    }
}
