// Saves a file in one go: first a temporary copy, then swapped in. If the PC loses power or Windows restarts halfway,
// the old file is still complete (a half-written settings.json would stop the bot from starting at all).
public static class SafeFile
{
    private static readonly object locker = new object();

    public static void WriteText(string path, string text)
    {
        lock (locker)
        {
            string temp = path + ".tmp";
            using (FileStream stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
            {
                byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true); // really on the disk, not only in Windows' memory
            }

            File.Move(temp, path, true);
        }
    }

    public static void WriteLines(string path, IEnumerable<string> lines)
    {
        WriteText(path, string.Concat(lines.Select(l => l + Environment.NewLine)));
    }
}
