using Microsoft.Win32;
using System;
using System.IO;
using System.Text.RegularExpressions;

namespace SoftcurseVaultCleaner
{
    internal static class StartupRegistration
    {
        internal const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        internal const string Backup = @"Software\Softcurse Systems\Vault Cleaner\DisabledRun";

        // Preserve the literal command, including environment variables, and its registry type.
        internal static void Move(RegistryKey source, RegistryKey destination, string name, string expected)
        {
            if (string.IsNullOrEmpty(name) || source.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not string command || command != expected)
                throw new IOException("The entry changed. Scan again.");
            var kind = source.GetValueKind(name);
            if (kind != RegistryValueKind.String && kind != RegistryValueKind.ExpandString)
                throw new IOException("Unsupported registry value type.");
            if (Array.Exists(destination.GetValueNames(), n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("An entry with this name already exists at the destination.");
            destination.SetValue(name, command, kind);
            destination.Flush();
            if (!Equals(destination.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), command) ||
                destination.GetValueKind(name) != kind ||
                !Equals(source.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), command) ||
                source.GetValueKind(name) != kind)
                throw new IOException("Verification failed. The source entry was retained.");
            source.DeleteValue(name);
        }

        internal static string LocalExecutable(string command)
        {
            string text = Environment.ExpandEnvironmentVariables(command ?? "").Trim();
            var match = Regex.Match(text, @"^(?:""([^""]+\.exe)""|(.+?\.exe))(?=\s|$)", RegexOptions.IgnoreCase);
            string path = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            return path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && Path.IsPathFullyQualified(path) ? path : "";
        }
    }
}
