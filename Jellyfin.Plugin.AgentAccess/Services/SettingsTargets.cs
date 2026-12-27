using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.AgentAccess.Data;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Model.Users;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>Settings that aren't kept in a settings file: people's permissions and choices, and when tasks run.</summary>
public partial class SettingsRunner
{
    private const string UnknownUser = "There's no user with that name.";

    /// <summary>User settings that hold library ids. An agent gives names, and the administrator sees names.</summary>
    private static readonly HashSet<string> LibraryLists = new(StringComparer.Ordinal)
    {
        nameof(UserPolicy.EnabledFolders), nameof(UserPolicy.EnableContentDeletionFromFolders), nameof(UserConfiguration.GroupedFolders),
        nameof(UserConfiguration.OrderedViews), nameof(UserConfiguration.LatestItemsExcludes), nameof(UserConfiguration.MyMediaExcludes),
    };

    /// <summary>Names of the scheduled tasks, for agents that may see them.</summary>
    public IEnumerable<string> TaskNames() => _tasks.ScheduledTasks.Select(w => w.Name).Order(StringComparer.OrdinalIgnoreCase);

    public static bool IsUserArea(string? area) => Is(area, Users) || Is(area, Preferences);

    private static bool Is(string? area, string name) => string.Equals(area?.Trim(), name, StringComparison.OrdinalIgnoreCase);

    private static Type UserType(string area) => Is(area, Users) ? typeof(UserPolicy) : typeof(UserConfiguration);

    private (Section? Section, string? Error) OpenUser(string area, string? target)
    {
        if (target is null)
        {
            return (null, $"Give target: the user's name, or \"{Everyone}\" for everyone who isn't an administrator.");
        }

        if (target.Equals(Everyone, StringComparison.OrdinalIgnoreCase) && _users.GetUserByName(target) is null)
        {
            return (Nobody(area, Everyone), null);
        }

        var all = _users.GetUsers().ToList();
        var found = Guid.TryParse(target, out var id)
            ? all.Where(u => u.Id == id).ToList()
            : all.Where(u => string.Equals(u.Username, target, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0)
        {
            // The stand-in an agent sees when it may read users but not their names.
            found = all.Where(u => Redactor.Alias(u.Id).Equals(target, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return found.Count == 1 ? (OfUser(area, found[0].Id, found[0].Username), null) : (null, UnknownUser);
    }

    private Section OfUser(string area, Guid id, string name)
    {
        UserDto Now() => _users.GetUserDto(_users.GetUserById(id) ?? throw new InvalidOperationException(UnknownUser), string.Empty);
        return Is(area, Users)
            ? new Section(Users, id, name, typeof(UserPolicy), () => Now().Policy, o => SavePolicy(id, (UserPolicy)o, Now().Policy), null)
            : new Section(Preferences, id, name, typeof(UserConfiguration), () => Now().Configuration, o => _users.UpdateConfigurationAsync(id, (UserConfiguration)o).GetAwaiter().GetResult(), null);
    }

    private void SavePolicy(Guid id, UserPolicy policy, UserPolicy now)
    {
        // Never written back from a copy: these decide who can sign in, and the count changes by itself.
        policy.IsAdministrator = now.IsAdministrator;
        policy.AuthenticationProviderId = now.AuthenticationProviderId;
        policy.PasswordResetProviderId = now.PasswordResetProviderId;
        policy.InvalidLoginAttemptCount = now.InvalidLoginAttemptCount;
        _users.UpdatePolicyAsync(id, policy).GetAwaiter().GetResult();
    }

    /// <summary>Stands for a user that isn't there, or for all of them, while a proposal is checked.</summary>
    private static Section Nobody(string area, string name) =>
        new(Is(area, Users) ? Users : Preferences, null, name, UserType(area), () => Is(area, Users) ? new UserPolicy { AuthenticationProviderId = "x", PasswordResetProviderId = "x" } : new UserConfiguration(), _ => throw new InvalidOperationException(UnknownUser), null);

    private static bool IsAdministrator(Section s) => s.Load() is UserPolicy { IsAdministrator: true };

    /// <summary>What a proposal calls its target. For a user it stays what the agent wrote, because the agent reads it back.</summary>
    private static string? Called(Section section, string? asked) => IsUserArea(section.Area) ? Text.Clean(asked, 100) : section.Name;

    /// <summary>All settings for one library, plugin, user or task.</summary>
    private sealed record Group((string Area, Guid? TargetId, string? Target) Key, List<SettingItem> Items);

    /// <summary>Turns "everyone" into one group for each user who isn't an administrator.</summary>
    private IEnumerable<Group> ForEachUser(IGrouping<(string Area, Guid? TargetId, string? Target), SettingItem> group)
    {
        if (!IsUserArea(group.Key.Area) || group.Key.TargetId is not null || !Is(group.Key.Target, Everyone) || _users.GetUserByName(Everyone) is not null)
        {
            return new[] { new Group(group.Key, group.ToList()) };
        }

        var people = _users.GetUsers().Where(u => _users.GetUserDto(u, string.Empty).Policy is { IsAdministrator: false }).OrderBy(u => u.Username, StringComparer.CurrentCultureIgnoreCase).ToList();
        return people.Count == 0
            ? new[] { new Group((group.Key.Area, Guid.Empty, null), group.ToList()) }
            : people.Select(u => new Group((group.Key.Area, u.Id, null), group.ToList()));
    }

    private (Section? Section, string? Error) OpenTask(string? target)
    {
        if (target is null)
        {
            return (null, "Give target: the task's name.");
        }

        var found = _tasks.ScheduledTasks.Where(w => Guid.TryParse(target, out var id) ? Guid.TryParse(w.Id, out var own) && own == id
            : w.Name.Equals(target, StringComparison.OrdinalIgnoreCase) || w.ScheduledTask.Key.Equals(target, StringComparison.OrdinalIgnoreCase)).ToList();
        return found.Count == 1
            ? (new Section(Tasks, Guid.Parse(found[0].Id), found[0].Name, typeof(TaskSettings), () => new TaskSettings { Schedule = found[0].Triggers.Select(TaskSchedule.Write).ToArray() }, o => SaveSchedule(found[0], (TaskSettings)o), null), null)
            : (null, "No scheduled task has that name.");
    }

    private static void SaveSchedule(IScheduledTaskWorker worker, TaskSettings settings) =>
        worker.Triggers = settings.Schedule.Select(x => TaskSchedule.Read(x) ?? throw new InvalidOperationException($"\"{x}\" isn't a schedule.")).ToArray();

    /// <summary>Replaces library names by ids, for the user settings that hold them. Anything else is returned as it is.</summary>
    private (JsonElement Value, string? Error) FromNames(Section section, SettingsCatalog.Found found, JsonElement value)
    {
        if (!IsUserArea(section.Area) || !LibraryLists.Contains(found.Leaf) || value.ValueKind != JsonValueKind.Array)
        {
            return (value, null);
        }

        var ids = new JsonArray();
        foreach (var x in value.EnumerateArray())
        {
            var name = x.ValueKind == JsonValueKind.String ? x.GetString()!.Trim() : string.Empty;
            var match = _library.GetVirtualFolders().Where(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (match.Count != 1 || !Guid.TryParse(match[0].ItemId, out var id))
            {
                return (value, $"{found.Name}: no library is called \"{Text.Clean(name, 60)}\".");
            }

            ids.Add(id.ToString("N"));
        }

        return (JsonSerializer.SerializeToElement(ids), null);
    }

    private JsonNode? ToNames(SettingsCatalog.Found found, JsonNode? value)
    {
        if (!LibraryLists.Contains(found.Leaf) || value is not JsonArray list)
        {
            return value;
        }

        var names = _library.GetVirtualFolders().Where(f => Guid.TryParse(f.ItemId, out _)).ToDictionary(f => Guid.Parse(f.ItemId), f => f.Name);
        return new JsonArray(list.Select(x => (JsonNode?)JsonValue.Create(Guid.TryParse(x?.ToString(), out var id) && names.TryGetValue(id, out var name) ? name : x?.ToString())).ToArray());
    }
}
