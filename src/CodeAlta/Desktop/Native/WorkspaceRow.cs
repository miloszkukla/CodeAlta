using Avalonia;
using Avalonia.Media;

namespace CodeAlta.Desktop.Native;

/// <summary>A flat, virtualized view of project and session groups, ordered by the workspace.</summary>
internal sealed record WorkspaceRow(NativeProject? Project, NativeSession? Session, string Detail)
{
    public bool Folder => Session is null;
    public string Title => Session?.Title ?? Project!.Name;
    public string Hint => Session is null ? Project!.Folder : $"{Title} · {Session.ProviderKey} · {Session.UpdatedAt.LocalDateTime:g}";
    public Thickness Indent => new(Session is not null && Project is not null ? 19 : 2, 0, 0, 0);
    public FontWeight Weight => Folder ? FontWeight.SemiBold : FontWeight.Normal;

    internal static IEnumerable<WorkspaceRow> Filter(NativeWorkspace workspace, string? search, DateTimeOffset now)
    {
        var query = search?.Trim() ?? "";
        bool Matches(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        var sessions = workspace.Sessions.ToLookup(s => s.ProjectId);
        foreach (var chat in sessions[null].Where(s => Matches(s.Title)))
            yield return new(null, chat, Age(now - chat.UpdatedAt));
        foreach (var project in workspace.Projects)
        {
            var showAll = Matches(project.Name) || Matches(project.Folder);
            var children = sessions[project.Id].Where(s => showAll || Matches(s.Title)).ToList();
            if (!showAll && children.Count == 0) continue;
            yield return new(project, null, children.Count == 0 ? "" : children.Count.ToString());
            foreach (var session in children)
                yield return new(project, session, Age(now - session.UpdatedAt));
        }
    }

    private static string Age(TimeSpan time) => time.TotalMinutes switch
    {
        < 1 => "now",
        < 60 => $"{(int)time.TotalMinutes}m",
        < 1440 => $"{(int)time.TotalHours}h",
        _ => $"{(int)time.TotalDays}d",
    };
}
