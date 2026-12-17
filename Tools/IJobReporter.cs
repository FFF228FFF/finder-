using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ArtFinder.Tools
{
    // Связь фоновой задачи с окном: журнал, прогресс, отмена.
    // Реализация потокобезопасна — вызывать можно из любого потока.
    internal interface IJobReporter
    {
        CancellationToken Token { get; }
        void Log(string line);
        void Report(int done, int total, string? text = null);
    }

    // Чтение текстовых описаний датасета в любой из встречающихся кодировок и атомарная запись файлов
    internal static class TextCodec
    {
        static TextCodec() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        public static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        // Возвращает (текст, название исходной кодировки)
        public static (string Text, string Encoding) Decode(byte[] raw)
        {
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                return (Encoding.Unicode.GetString(raw, 2, raw.Length - 2), "UTF-16");
            if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
                return (Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2), "UTF-16");
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                return (Encoding.UTF8.GetString(raw, 3, raw.Length - 3), "UTF-8 BOM");
            try { return (StrictUtf8.GetString(raw), "UTF-8"); }
            catch (DecoderFallbackException) { return (Encoding.GetEncoding(1251).GetString(raw), "CP1251"); }
        }
    }

    // Единая атомарная запись через временный .part-файл с гарантированной очисткой при сбое
    internal static class AtomicFile
    {
        private static string TempPath(string path) => $"{path}.{Guid.NewGuid():N}.part";

        public static void Write(string path, Action<FileStream> writeAction, bool overwrite = true)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = TempPath(path);
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    writeAction(fs);
                }
                File.Move(tmp, path, overwrite);
            }
            finally
            {
                TryDelete(tmp);
            }
        }

        public static void WriteBytes(string path, byte[] data, bool overwrite = true) =>
            Write(path, fs => fs.Write(data, 0, data.Length), overwrite);

        public static async Task WriteStreamAsync(string path, Stream source, bool overwrite = true, CancellationToken ct = default)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = TempPath(path);
            try
            {
                await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                                     bufferSize: 81920, useAsync: true))
                {
                    await source.CopyToAsync(fs, ct);
                }
                File.Move(tmp, path, overwrite);
            }
            finally
            {
                TryDelete(tmp);
            }
        }

        public static async Task WriteBytesAsync(string path, ReadOnlyMemory<byte> data, bool overwrite = true)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = TempPath(path);
            try
            {
                await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                                     bufferSize: 65536, useAsync: true))
                {
                    await fs.WriteAsync(data, CancellationToken.None);
                }
                File.Move(tmp, path, overwrite);
            }
            finally
            {
                TryDelete(tmp);
            }
        }

        public static Task WriteTextAsync(string path, string text, Encoding encoding, bool overwrite = true) =>
            WriteBytesAsync(path, encoding.GetBytes(text), overwrite);

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* игнорируем ошибку очистки временного файла */ }
        }
    }
}
