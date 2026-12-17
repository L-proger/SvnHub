namespace SvnHub.App.Support;

public static class JenkinsPath
{
    public static bool IsName(string name) =>
        name is { Length: > 0 and <= 255 } && name == name.Trim() && name is not ("." or "..") &&
        !name.Any(char.IsControl) && name.IndexOfAny("\\/:?*<>|\"%#[];&$!^".ToCharArray()) < 0;

    public static bool IsFolder(string path) =>
        path.Length == 0 || path.Length <= 2048 && path.Split('/').All(IsName);

    public static bool IsProject(string path) => !string.IsNullOrEmpty(path) && IsFolder(path);

    public static string Child(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;
    public static string Parent(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];

    public static Uri Item(Uri server, string fullName)
    {
        if (fullName.Length == 0) return server;
        if (!IsFolder(fullName)) throw new ArgumentException("Invalid Jenkins path.", nameof(fullName));
        return new Uri(server, string.Concat(fullName.Split('/').Select(name => "job/" + Uri.EscapeDataString(name) + "/")));
    }
}
