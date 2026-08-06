using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.IO;
using System.Net.Http;
using static balatro_mobile_maker.Program;
using System.Diagnostics;
using System.IO.Compression;
using ICSharpCode.SharpZipLib.Zip;

namespace balatro_mobile_maker;
internal class Tools
{
    public static FastZip fastZip = new FastZip();

    public enum ProcessTools
    {
        ADB,
        Java,
    }

    public static void useTool(ProcessTools tool, string args)
    {
        switch (tool)
        {
            case ProcessTools.ADB:
                Platform.useADB(args);
                break;
            case ProcessTools.Java:
                Platform.useOpenJDK(args);
                break;
        }
    }

    public static bool directoryExists(string path)
    {
        return Directory.Exists(path);
    }
    
    public static void fileMove(string source, string dest)
    {
        fileCopy(source, dest);
        tryDelete(source);
    }

    public static void fileCopy(string source, string dest)
    {
        if (!fileExists(source))
            return;

        if (fileExists(dest))
            tryDelete(dest);

        File.Copy(source, dest);
    }

    public static bool fileExists(string file)
    {
        return File.Exists(file);
    }

    public static void extractZip(string file, string directory)
    {
        fastZip.ExtractZip(file, directory, null);
    }

    public static void compressZip(string directory, string file)
    {
        fastZip.CreateZip(file, directory, true, null);
    }

    public static void tryDelete(string target)
    {
        if (Directory.Exists(target))
        {
            if (_verboseMode)
                Log("Deleting \"" + target + "/\"...");
            Directory.Delete(target, true);
        }

        if (File.Exists(target))
        {
            if (_verboseMode)
                Log("Deleting \"" + target + "\"...");
            File.Delete(target);
        }
    }

    /// <summary>
    /// Attempts to download a file, reusing an existing intact copy when one is present.
    /// Downloads are written to a temporary file and only moved into place once verified,
    /// so an interrupted run can never leave a corrupt file behind.
    /// </summary>
    /// <param name="name">Friendly name for file (for logging)</param>
    /// <param name="link">Download URL</param>
    /// <param name="fileName">File path to save to</param>
    public static void TryDownloadFile(string name, string link, string fileName)
    {
        //If the file already exists, verify that it is intact before reusing it.
        //A partial or corrupt file (e.g. left behind by an interrupted previous run)
        //must not be silently reused, otherwise tools like apktool fail with
        //"Invalid or corrupt jarfile" errors that are hard to diagnose.
        if (File.Exists(fileName))
        {
            if (IsValidDownload(fileName))
            {
                Log(fileName + " already exists.");
                return;
            }

            Log("\"" + fileName + "\" is corrupt or incomplete. Re-downloading " + name + "...");
            tryDelete(fileName);
        }

        Log("Downloading " + name + "...");
        string tempFile = fileName + ".part";
        tryDelete(tempFile);

        try
        {
            using (var client = new HttpClient())
            {
                //Large downloads (the OpenJDK tarball is ~200 MB) need a generous timeout
                client.Timeout = TimeSpan.FromMinutes(30);

                using (var response = client.GetAsync(link, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        Log("Failed to download " + name + "! The server returned: (" + (int)response.StatusCode + ") " + response.ReasonPhrase + ".");
                        Exit();
                        return;
                    }

                    using (var responseStream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        responseStream.CopyTo(fileStream);
                    }
                }
            }

            //Make sure the download is complete and valid before committing it
            if (!IsValidDownload(tempFile))
            {
                Log("Failed to download " + name + "! The downloaded file is invalid or incomplete.");
                Exit();
                return;
            }

            File.Move(tempFile, fileName, true);
        }
        catch (Exception e)
        {
            Log("Failed to download " + name + "! " + e.Message);
            Exit();
        }
    }

    /// <summary>
    /// Verifies that a downloaded file is intact.
    /// Zip archives are validated structurally; gzip files are checked against their
    /// ISIZE trailer. Anything else (e.g. an HTML error page saved in place of the
    /// requested file) is rejected.
    /// </summary>
    public static bool IsValidDownload(string fileName)
    {
        try
        {
            if (!File.Exists(fileName))
                return false;

            if (new FileInfo(fileName).Length == 0)
                return false;

            using (var stream = File.OpenRead(fileName))
            {
                byte[] header = new byte[4];
                if (stream.Read(header, 0, header.Length) != header.Length)
                    return false;

                //Zip / jar / apk ("PK..")
                if (header[0] == 0x50 && header[1] == 0x4B)
                    return IsValidZip(fileName);

                //gzip ("\x1f\x8b")
                if (header[0] == 0x1F && header[1] == 0x8B)
                    return IsValidGZip(fileName);
            }

            //Unexpected format
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Validates a zip archive by reading its central directory.
    /// Truncated downloads throw InvalidDataException here.
    /// </summary>
    private static bool IsValidZip(string fileName)
    {
        try
        {
            using (var archive = System.IO.Compression.ZipFile.OpenRead(fileName))
            {
                _ = archive.Entries;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Validates a gzip file by comparing the amount of decompressed data against
    /// the ISIZE field stored in the gzip trailer. GZipStream itself does not verify
    /// the trailer, so a truncated file would otherwise go unnoticed.
    /// </summary>
    private static bool IsValidGZip(string fileName)
    {
        try
        {
            using (var file = File.OpenRead(fileName))
            {
                //Too small to contain a gzip header + payload + trailer
                if (file.Length < 18)
                    return false;

                //Read the ISIZE field (uncompressed size modulo 2^32) from the trailer
                file.Position = file.Length - 4;
                byte[] isizeBytes = new byte[4];
                if (file.Read(isizeBytes, 0, isizeBytes.Length) != isizeBytes.Length)
                    return false;
                uint storedIsize = BitConverter.ToUInt32(isizeBytes, 0);

                //Decompress and count the output
                file.Position = 0;
                using (var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true))
                {
                    byte[] buffer = new byte[65536];
                    uint decompressedSize = 0;
                    int read;
                    while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                        decompressedSize += (uint)read;

                    return decompressedSize == storedIsize;
                }
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Wrapper for logging to the console.
    /// </summary>
    /// <param name="text">Text to be logged.</param>
    // This saves me from writing Console.WriteLine a million times
    // ReSharper disable once GrammarMistakeInComment
    // There's probably a better way to make an alias in C#. Oh well
    public static void Log(string text)
    {
        Console.WriteLine(text);
    }

    /// <summary>
    /// Exits the application after the user presses any key
    /// </summary>
    public static void Exit()
    {
        View.Cleanup();
        Log("Press any key to exit...");
        try
        {
            Console.ReadKey();
        }
        catch (InvalidOperationException)
        {
            //No console is available (e.g. stdin is redirected); nothing to wait for
        }
        Environment.Exit(1);
    }

    /// <summary>
    /// Prints output (or errors) if verbose mode is enabled
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private static void ProcessOutputHandler(object sender, DataReceivedEventArgs e)
    {
        string data = e.Data;
        if (_verboseMode && data != null && data != "")
            try //I got System.InvalidOperationException here once. Seems to happen if ADB exits fatally
            {
                Log("[" + ((System.Diagnostics.Process)sender).ProcessName + "]: " + data);
            }
            catch
            {
                Log("Error Occurred!");
            }
        //I'd like to use another color for this text specifically, but I'm not sure if it's possible.
    }

    /// <summary>
    /// Starts process using the platform's shell
    /// Currently this is restricted to Windows.
    /// </summary>
    /// <param name="args">Command to pass to the shell</param>
    /// <returns>Process, post finishing, or null if the process could not be started.</returns>
    public static Process RunCommand(string command, string args)
    {
        //Create a new cmd process
        Process commandLineProcess = new Process();
        commandLineProcess.StartInfo.FileName = command;
        commandLineProcess.StartInfo.CreateNoWindow = true;
        commandLineProcess.StartInfo.UseShellExecute = false;

        //Output and error handling
        commandLineProcess.StartInfo.RedirectStandardOutput = true;
        commandLineProcess.StartInfo.RedirectStandardError = true;
        commandLineProcess.OutputDataReceived += ProcessOutputHandler;
        commandLineProcess.ErrorDataReceived += ProcessOutputHandler;

        //Apply args
        commandLineProcess.StartInfo.Arguments = args;

        //Start the process
        try
        {
            commandLineProcess.Start();
        }
        catch (Exception e)
        {
            //e.g. the binary does not exist, or is not executable
            Log("Failed to start \"" + command + "\": " + e.Message);
            return null;
        }

        commandLineProcess.BeginOutputReadLine();

        //This could be changed to allow for multi-threading, but that's handled with System.Threading anyway
        commandLineProcess.WaitForExit();

        //Check for errors. (Previously this was attached to the Exited event, which never
        //fired because EnableRaisingEvents was never set.)
        if (commandLineProcess.ExitCode != 0)
        {
            Log("An unexpected error occurred while running \"" + command + "\"!");
            if (!_verboseMode)
                Log("Try running in verbose mode to determine the cause of the error.");
        }

        //Return the process
        return commandLineProcess;
    }

    /// <summary>
    /// Prompt user for a 'Y' or a 'N' (not case-sensitive)
    /// </summary>
    /// <param name="question">Prompt for the user</param>
    /// <returns>Status of prompt - true for 'Y', false for 'N'</returns>
    public static bool AskQuestion(string question)
    {
        string input = null;
        do
        {
            if (input != null)
                Log("Enter either 'Y' or 'N'!");
            Log(question + " (y/n):");
            input = Console.ReadLine()?.ToLower();

            //No more input available (e.g. stdin was closed); nothing left to ask
            if (input == null)
                Exit();
        } while (input != "y" && input != "n");

        return input == "y";
    }

    public static void ModifyZip()
    {
        string existingZipFile = "balatro-base.zip";
        string newFilePath = "game.love";
        string arcname = "Payload/Balatro.app/game.love";

        using (ZipArchive archive = System.IO.Compression.ZipFile.Open(existingZipFile, ZipArchiveMode.Update))
        {
            archive.CreateEntryFromFile(newFilePath, arcname);
        }
    }
}
