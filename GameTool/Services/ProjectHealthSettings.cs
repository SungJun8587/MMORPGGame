using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Game.Tool;

internal sealed class ProjectHealthSettings
{
    public ProjectHealthSettings() { }
    [JsonRequired]
    public int SchemaVersion { get; set; }
    [JsonRequired]
    public List<ProjectHealthGroup> Groups { get; set; } = new();
    public BuildPreferences? BuildSettings { get; set; }
    public BuildDiscoverySettings? BuildDiscovery { get; set; }
    public List<ProjectBuildTarget> BuildTargets { get; set; } = new();
}

internal sealed class ProjectHealthGroup
{
    public ProjectHealthGroup() { }
    public string Name { get; set; } = "";
    public List<ProjectHealthCheck> Checks { get; set; } = new();
}

internal sealed class ProjectHealthCheck
{
    public ProjectHealthCheck() { }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Root { get; set; } = "Repository";
    public string? BuildTargetId { get; set; }
    public string Type { get; set; } = "";
    public string Path { get; set; } = "";
    public string[] Patterns { get; set; } = Array.Empty<string>();
    public bool Recursive { get; set; }
    public int MinCount { get; set; } = 1;
}

internal sealed class BuildPreferences
{
    public BuildPreferences() { }
    public string DefaultConfiguration { get; set; } = "Release";
    public string DefaultOperation { get; set; } = "build";
    public string[] Configurations { get; set; } = new[] { "Release", "Debug" };
    public string[] Operations { get; set; } = new[] { "build", "rebuild", "clean" };
}

internal sealed class BuildDiscoverySettings
{
    public BuildDiscoverySettings() { }
    public string[] Patterns { get; set; } = new[] { "*.sln", "*.slnx", "*.csproj" };
    public string[] ExcludeDirectories { get; set; } = new[] { "Bin", "obj", ".vs", ".git", "Assets" };
}

internal sealed class ProjectBuildTarget
{
    public ProjectBuildTarget() { }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string? DisplayName { get; set; }
    public string? ParentId { get; set; }
    public int DisplayOrder { get; set; }
    public int BuildOrder { get; set; }
    public bool DefaultSelected { get; set; } = true;
    public string? PreferredTarget { get; set; }
    public string Path { get; set; } = "";
    public bool Recursive { get; set; } = true;
    public bool AutoDiscover { get; set; } = true;
    // Paths relative to this target's Path, not to the repository.
    public string[] ExplicitTargets { get; set; } = Array.Empty<string>();
    // Optional publishable .csproj path relative to Path; empty means build-only.
    public string? PublishProject { get; set; }
    public override string ToString() => Name;
}

internal sealed class ProjectBuildDiscoveryResult
{
    public List<string> Paths { get; } = new();
    public List<string> Warnings { get; } = new();
}
