namespace PcAgent;

sealed partial class Agent
{
    // Updating itself ------------------------------------------------------------------------------------------------
    /// Fetches the newest app from the server, checks it against the SHA-256 the server sent, swaps it in (Windows lets
    /// a running exe be renamed, not overwritten) and starts it; the new copy waits for this one to exit.
    async Task Update(string version, string sha256)
    {
        try
        {
            var bytes = await wait.GetByteArrayAsync(Url("/pc/agent"));
            if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                Note.Show("The update didn't download cleanly. Try again from the page.", 10);
                return;
            }
            var exe = Environment.ProcessPath!;
            var dir = Path.GetDirectoryName(exe)!;
            string fresh = Path.Combine(dir, "PcAgent.new.exe"), old = Path.Combine(dir, "PcAgent.old.exe");
            await File.WriteAllBytesAsync(fresh, bytes);
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            File.Move(fresh, exe);
            Process.Start(new ProcessStartInfo(exe, $"--after {Environment.ProcessId}") { UseShellExecute = false });
            tray.Visible = false;
            Application.Exit();
        }
        catch
        {
            Note.Show($"Couldn't update to {version}. The app keeps running as {Version}.", 10);
        }
    }
}
