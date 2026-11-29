// ================================================================
//  ИКОНКИ МОДОВ С MODRINTH
//
//  Modrinth отдаёт часть иконок в .webp, а System.Drawing его не
//  читает: раньше все карточки рисовали одинаковую градиентную
//  плитку с инициалами. Здесь иконка скачивается один раз,
//  декодируется (GDI+ для png/jpg, Windows Imaging Component для
//  webp) и кладётся в кэш на диске. Дальше карточка читает PNG.
//
//  Загрузка фоновая: список модов не ждёт сеть, карточка сначала
//  рисует фолбэк-плитку, а когда иконка приехала — перерисовывается.
// ================================================================
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Media.Imaging;

static class ModIcons
{
    // 96 — с запасом под масштабирование интерфейса до 150%
    const int OutSize = 96;
    const int TimeoutMs = 12000;

    static readonly Dictionary<string, Bitmap> mem = new Dictionary<string, Bitmap>();
    static readonly object sync = new object();
    static readonly HashSet<string> loading = new HashSet<string>();

    // Последняя причина отказа — только для диагностики (--icons-test)
    public static string LastError = "";

    static string Dir { get { return Path.Combine(Cfg.DataDir, "icons"); } }

    // Готовая иконка или null. Первый вызов для нового мода запускает
    // фоновую загрузку и сразу возвращает null — UI не блокируется.
    // done вызывается из фонового потока: вызывающий сам делает Invoke.
    public static Bitmap Get(string id, string url, Action done)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (sync)
        {
            Bitmap cached;
            if (mem.TryGetValue(id, out cached)) return cached;
        }

        string file = PathFor(id);
        Bitmap disk = ReadFile(file);
        if (disk != null)
        {
            lock (sync) mem[id] = disk;
            return disk;
        }

        if (string.IsNullOrEmpty(url)) return null;
        lock (sync)
        {
            if (loading.Contains(id)) return null;
            loading.Add(id);
        }

        string u = url;
        Thread t = new Thread((ThreadStart)delegate
        {
            Bitmap bmp = null;
            try { bmp = Fetch(u); } catch { }
            if (bmp != null)
            {
                try { Save(file, bmp); } catch { }
                lock (sync) mem[id] = bmp;
            }
            lock (sync) loading.Remove(id);
            if (bmp != null && done != null)
            {
                try { done(); } catch { }
            }
        });
        t.IsBackground = true;
        t.Start();
        return null;
    }

    static Bitmap ReadFile(string file)
    {
        if (!File.Exists(file)) return null;
        try
        {
            using (MemoryStream ms = new MemoryStream(File.ReadAllBytes(file)))
            using (Image src = Image.FromStream(ms))
                return new Bitmap(src);
        }
        catch
        {
            // битый кэш — удаляем, чтобы не мешал повторной попытке
            try { File.Delete(file); } catch { }
            return null;
        }
    }

    static string PathFor(string id)
    {
        System.Text.StringBuilder sb = new System.Text.StringBuilder(id.Length);
        foreach (char c in id)
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        return Path.Combine(Dir, sb.ToString() + ".png");
    }

    static void Save(string file, Bitmap bmp)
    {
        Directory.CreateDirectory(Dir);
        bmp.Save(file, ImageFormat.Png);
    }

    // ---------- отладка: прямой fetch для автотеста иконок ----------

    public static Bitmap DebugFetch(string url)
    {
        return Fetch(url);
    }

    static Bitmap Fetch(string url)
    {
        byte[] data = null;
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.Timeout = TimeoutMs;
        req.ReadWriteTimeout = TimeoutMs;
        req.UserAgent = "LuxeLauncher/" + Cfg.AppVersion;
        req.Accept = "image/*";
        using (WebResponse resp = req.GetResponse())
        using (Stream s = resp.GetResponseStream())
        using (MemoryStream ms = new MemoryStream())
        {
            byte[] buf = new byte[16384];
            int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
            data = ms.ToArray();
        }
        if (data == null || data.Length < 80) return null;

        Bitmap src = Decode(data);
        if (src == null) return null;
        try { return Crop(src); }
        finally { try { src.Dispose(); } catch { } }
    }

    // Сначала GDI+ (png/jpg/gif — быстро), при неудаче — WPF-декодер.
    // WPF идёт через тот же Windows Imaging Component, но умеет
    // вытягивать кадр из WebP даже там, где прямой COM-путь отдаёт
    // «не найден подходящий декодер» (0x88982F44): он подбирает
    // декодер по содержимому, а не по контейнеру потока.
    static Bitmap Decode(byte[] data)
    {
        try
        {
            using (MemoryStream ms = new MemoryStream(data))
            using (Image img = Image.FromStream(ms))
                return new Bitmap(img);
        }
        catch (Exception ex) { LastError = "gdi: " + ex.GetType().Name; }

        try
        {
            using (MemoryStream ms = new MemoryStream(data))
            {
                BitmapDecoder dec = BitmapDecoder.Create(ms,
                    BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.OnLoad);
                if (dec == null || dec.Frames == null || dec.Frames.Count == 0)
                {
                    LastError = "wpf: нет кадров";
                    return null;
                }
                BitmapFrame bf = dec.Frames[0] as BitmapFrame ?? BitmapFrame.Create(dec.Frames[0]);
                using (MemoryStream png = new MemoryStream())
                {
                    PngBitmapEncoder enc = new PngBitmapEncoder();
                    enc.Frames.Add(bf);
                    enc.Save(png);
                    png.Position = 0;
                    using (Image img = Image.FromStream(png))
                        return new Bitmap(img);
                }
            }
        }
        catch (Exception ex)
        {
            LastError = "wpf: " + ex.GetType().Name;
            return null;
        }
    }

    static Bitmap Crop(Bitmap src)
    {
        int side = Math.Min(src.Width, src.Height);
        int sx = (src.Width - side) / 2;
        int sy = (src.Height - side) / 2;
        Bitmap dst = new Bitmap(OutSize, OutSize, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(dst))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(src, new Rectangle(0, 0, OutSize, OutSize),
                new Rectangle(sx, sy, side, side), GraphicsUnit.Pixel);
        }
        return dst;
    }
}
