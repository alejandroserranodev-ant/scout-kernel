using System.Text.Json;
using System.Text.Json.Nodes;

namespace Scout.Cli.Install;

internal static class ScoutSessionHooks
{
    internal const string SessionStart = "SessionStart";
    internal const string UserPromptSubmit = "UserPromptSubmit";
    internal const string PostToolUse = "PostToolUse";
    private const string EditTools = "Edit|Write|MultiEdit";
    private const int PlanTimeoutSeconds = 30;
    private const int ReviewTimeoutSeconds = 20;
    private const string ConfigFile = "scout-session.json";
    private static readonly string[] Events = [SessionStart, UserPromptSubmit, PostToolUse];
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    internal static bool Configure(JsonObject settings, string client, bool install)
    {
        var command = $"scout session-hook {client}";
        var hooks = (JsonObject?)settings["hooks"];
        if (hooks is null)
        {
            if (!install)
            {
                return false;
            }

            hooks = new JsonObject();
            settings["hooks"] = hooks;
        }

        var changed = false;
        foreach (var eventName in Events)
        {
            var groups = (JsonArray?)hooks[eventName] ?? [];
            if (install)
            {
                if (groups.OfType<JsonObject>().Any(group => group["hooks"] is JsonArray handlers &&
                    handlers.OfType<JsonObject>().Any(handler => IsScout(handler, command))))
                {
                    continue;
                }

                var group = new JsonObject
                {
                    ["hooks"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = command,
                        ["timeout"] = eventName switch { UserPromptSubmit => PlanTimeoutSeconds, PostToolUse => ReviewTimeoutSeconds, _ => 10 },
                        ["statusMessage"] = eventName switch
                        {
                            UserPromptSubmit => "Scout is preparing the plan for this task",
                            PostToolUse => "Scout is reviewing the edit",
                            _ => "Loading Scout project context"
                        }
                    })
                };
                if (eventName == PostToolUse)
                {
                    group["matcher"] = EditTools;
                }

                groups.Add(group);
                if (groups.Parent is null)
                {
                    hooks[eventName] = groups;
                }

                changed = true;
                continue;
            }

            var removed = false;
            foreach (var existing in groups.OfType<JsonObject>().ToArray())
            {
                if (existing["hooks"] is not JsonArray handlers)
                {
                    continue;
                }

                var owned = handlers.OfType<JsonObject>().Where(handler => IsScout(handler, command)).ToArray();
                foreach (var handler in owned)
                {
                    handlers.Remove(handler);
                }

                if (owned.Length > 0)
                {
                    removed = true;
                    if (handlers.Count == 0)
                    {
                        groups.Remove(existing);
                    }
                }
            }

            if (groups.Count == 0 && removed)
            {
                hooks.Remove(eventName);
            }

            changed |= removed;
        }

        if (!install && changed && hooks.Count == 0)
        {
            settings.Remove("hooks");
        }

        return changed;
    }

    private static bool IsScout(JsonObject handler, string command) =>
        (string?)handler["command"] == command;

    internal static string[] SaveBinding(string configDirectory, string? kernel, bool dryRun)
    {
        var path = Path.Combine(configDirectory, ConfigFile);
        if (kernel is null)
        {
            if (!File.Exists(path))
            {
                return [];
            }

            if (!dryRun)
            {
                File.Delete(path);
            }

            return [path];
        }

        var root = Path.GetDirectoryName(configDirectory)!;
        var binding = JsonSerializer.Serialize(new SessionBinding(Path.GetRelativePath(root, kernel).Replace('\\', '/')), Format) + "\n";
        if (File.Exists(path) && File.ReadAllText(path) == binding)
        {
            return [];
        }

        if (!dryRun)
        {
            Directory.CreateDirectory(configDirectory);
            File.WriteAllText(path, binding);
        }

        return [path];
    }

    internal static (string Repository, string Kernel)? Resolve(string cwd, string client)
    {
        for (var project = new DirectoryInfo(cwd); project is not null; project = project.Parent)
        {
            var file = Path.Combine(project.FullName, "." + client, ConfigFile);
            if (File.Exists(file))
            {
                var binding = JsonSerializer.Deserialize<SessionBinding>(File.ReadAllText(file));
                return binding is null ? null : (project.FullName, Path.GetFullPath(binding.Kernel, project.FullName));
            }

            if (Path.Exists(Path.Combine(project.FullName, ".git")))
            {
                break;
            }
        }

        return null;
    }

    private sealed record SessionBinding(string Kernel);
}
