namespace OutputFolderWrites;

/// <summary>Writes a file beside the tests, in their output folder, and removes it again (#880).</summary>
public static class Store
{
    // Clears the file a save left. Removing the delete leaves the file behind: nothing reads it again in the test that
    // ran, so that mutant survives, but the next process to run in the same folder finds it.
    public static void Clear(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    // What is written is never read back: "saved" -> "" is an honest survivor, wherever it runs.
    public static void Save(string path) => File.WriteAllText(path, "saved");
}
