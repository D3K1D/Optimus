namespace OptimizationTool.Engine.Commands;

/// <summary>
/// S-follow: the step guard's one look at the disk (<see cref="ClassifyContext.ItemExists"/>): is a file or folder at a
/// full drive path now. Read-only. A network drive, or any error, answers "there", so the guard keeps the tag it would
/// give without looking.
/// </summary>
public static class GuardDisk
{
    public static bool Exists(string fullPath)
    {
        try
        {
            if (fullPath.Length < 3 || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':' || fullPath[2] != '\\') return true;
            var drive = new DriveInfo(fullPath[..1]);
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)) return true;
            return File.Exists(fullPath) || Directory.Exists(fullPath);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return true; }
    }
}
