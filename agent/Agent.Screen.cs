namespace PcAgent;

sealed partial class Agent
{
    // A parent's look at the screen ---------------------------------------------------------------------------------
    /// One picture of the screen the window in front is on, scaled to at most 1600 pixels wide, sent as a JPEG. It
    /// copies what Windows has already drawn (one BitBlt, off the UI thread, at low priority) and touches no window,
    /// so the game keeps focus and keeps running. A game in exclusive fullscreen, or video with copy protection, can
    /// come out black.
    async Task Screenshot()
    {
        try
        {
            var jpeg = await Task.Run(() =>
            {
                var th = Thread.CurrentThread;
                var was = th.Priority;
                th.Priority = ThreadPriority.BelowNormal;
                try
                {
                    var w = Native.GetForegroundWindow();
                    var b = (w != IntPtr.Zero ? Screen.FromHandle(w) : Screen.PrimaryScreen!).Bounds;
                    using var full = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    using (var g = Graphics.FromImage(full)) g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size, CopyPixelOperation.SourceCopy);
                    var scale = Math.Min(1.0, 1600.0 / b.Width);
                    using var small = new Bitmap(Math.Max(1, (int)(b.Width * scale)), Math.Max(1, (int)(b.Height * scale)), System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    using (var g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(full, 0, 0, small.Width, small.Height);
                    }
                    var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                    using var ps = new System.Drawing.Imaging.EncoderParameters(1);
                    ps.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 72L);
                    using var ms = new MemoryStream();
                    small.Save(ms, codec, ps);
                    return ms.ToArray();
                }
                finally { th.Priority = was; }
            });
            using var content = new ByteArrayContent(jpeg);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            using var r = await wait.PutAsync(Url("/pc/screenshot"), content);
        }
        catch { /* the page shows no picture; the parent can try again */ }
    }
}
