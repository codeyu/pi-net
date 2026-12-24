// Shared by all test projects, see Directory.Build.props.

namespace PiNet.Tests;

internal static class TempFolder
{
    /// <summary>
    /// Delete removes a folder with all that is in it. On Windows a program that is just
    /// ending still holds the folder it ran in, so it waits a little for that.
    /// </summary>
    public static void Delete(string folder)
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) when (tries > 0)
            {
                return;
            }
            catch (IOException) when (tries < 100)
            {
                Thread.Sleep(50);
            }
        }
    }
}
