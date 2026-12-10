using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>JSON profiles stored in profiles\&lt;module&gt;\ next to the executable.</summary>
    public sealed class ProfileStore : IProfileStore
    {
        private const int DeleteRetryCount = 5;
        private const int RetryDelayMs = 30;

        public ProfileStore(string appDirectory, string module)
        {
            ModuleDirectory = Path.Combine(appDirectory, "profiles", module);
            Directory.CreateDirectory(ModuleDirectory);
        }

        public string ModuleDirectory { get; }

        public IReadOnlyList<string> List()
        {
            try
            {
                return Directory.EnumerateFiles(ModuleDirectory, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch { return Array.Empty<string>(); }
        }

        /// <summary>Case-insensitive existence check against the real profile directory.</summary>
        public bool Exists(string name) => ResolvePath(name) != null;

        public T Load<T>(string name) where T : class
        {
            var path = ResolvePath(name);
            if (path == null) return null;
            try
            {
                // Read with Delete sharing so an open profile never blocks a subsequent delete.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return JsonSerializer.Deserialize<T>(reader.ReadToEnd(), AppSettings.JsonOptions);
            }
            catch { return null; }
        }

        public void Save<T>(string name, T profile) where T : class
        {
            Directory.CreateDirectory(ModuleDirectory);
            var path = PathFor(name);
            var tmp = path + ".tmp";
            var utf8NoBom = new UTF8Encoding(false);
            try
            {
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, utf8NoBom))
                    writer.Write(JsonSerializer.Serialize(profile, AppSettings.JsonOptions));
                MoveIntoPlace(tmp, path);
            }
            catch
            {
                TryDelete(tmp);
                throw;
            }
        }

        /// <summary>
        /// Non-blocking profile save for async callers. The retry delays between File.Move
        /// attempts are awaited (<see cref="Task.Delay"/>) instead of Thread.Sleep, so a
        /// hostile AV/lock window can never freeze the calling thread; the on-disk result is
        /// byte-identical to <see cref="Save"/>.
        /// </summary>
        public async Task SaveAsync<T>(string name, T profile) where T : class
        {
            Directory.CreateDirectory(ModuleDirectory);
            var path = PathFor(name);
            var tmp = path + ".tmp";
            var utf8NoBom = new UTF8Encoding(false);
            try
            {
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, utf8NoBom))
                    await writer.WriteAsync(JsonSerializer.Serialize(profile, AppSettings.JsonOptions))
                        .ConfigureAwait(false);
                await MoveIntoPlaceAsync(tmp, path).ConfigureAwait(false);
            }
            catch
            {
                TryDelete(tmp);
                throw;
            }
        }

        public void Delete(string name)
        {
            var wanted = NormalizeName(name);
            try
            {
                // Enumerate instead of trusting one computed path: this also removes an
                // old file whose on-disk casing differs from the selected display name.
                var matches = Directory.EnumerateFiles(ModuleDirectory, "*.json")
                    .Where(path => string.Equals(Path.GetFileNameWithoutExtension(path), wanted,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var path in matches) DeleteWithRetry(path);
            }
            catch (DirectoryNotFoundException) { /* nothing stored yet */ }
        }

        private string ResolvePath(string name)
        {
            var wanted = NormalizeName(name);
            var direct = Path.Combine(ModuleDirectory, wanted + ".json");
            if (File.Exists(direct)) return direct;
            try
            {
                return Directory.EnumerateFiles(ModuleDirectory, "*.json")
                    .FirstOrDefault(path => string.Equals(Path.GetFileNameWithoutExtension(path), wanted,
                        StringComparison.OrdinalIgnoreCase));
            }
            catch { return null; }
        }

        private string PathFor(string name)
            => Path.Combine(ModuleDirectory, NormalizeName(name) + ".json");

        private static string NormalizeName(string name)
        {
            var safe = (name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(safe) || safe == "." || safe == "..") safe = "unnamed";
            foreach (var c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
            safe = safe.Trim().TrimEnd('.');
            return string.IsNullOrWhiteSpace(safe) ? "unnamed" : safe;
        }

        // Sync wrappers keep the existing synchronous save/delete contracts byte-identical:
        // GetAwaiter().GetResult() blocks the caller exactly as long as the former
        // Thread.Sleep loop did, and ConfigureAwait(false) makes that safe on any thread.

        private static void MoveIntoPlace(string tmp, string path)
            => MoveIntoPlaceAsync(tmp, path).GetAwaiter().GetResult();

        private static async Task MoveIntoPlaceAsync(string tmp, string path)
        {
            for (var attempt = 0; attempt < DeleteRetryCount; attempt++)
            {
                try { File.Move(tmp, path, overwrite: true); return; }
                catch (IOException) when (attempt < DeleteRetryCount - 1)
                {
                    TryClearAttributes(path);
                    await Task.Delay(RetryDelayMs).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException) when (attempt < DeleteRetryCount - 1)
                {
                    TryClearAttributes(path);
                    await Task.Delay(RetryDelayMs).ConfigureAwait(false);
                }
            }
            File.Move(tmp, path, overwrite: true);
        }

        private static void DeleteWithRetry(string path)
            => DeleteWithRetryAsync(path).GetAwaiter().GetResult();

        private static async Task DeleteWithRetryAsync(string path)
        {
            for (var attempt = 0; attempt < DeleteRetryCount; attempt++)
            {
                try { File.Delete(path); return; }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
                catch (IOException) when (attempt < DeleteRetryCount - 1)
                {
                    TryClearAttributes(path);
                    await Task.Delay(RetryDelayMs).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException) when (attempt < DeleteRetryCount - 1)
                {
                    TryClearAttributes(path);
                    await Task.Delay(RetryDelayMs).ConfigureAwait(false);
                }
            }
            TryClearAttributes(path);
            File.Delete(path);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { /* best-effort cleanup of a temp file */ }
        }

        private static void TryClearAttributes(string path)
        {
            try
            {
                if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            }
            catch { /* the next retry will surface a real failure if one remains */ }
        }
    }
}
