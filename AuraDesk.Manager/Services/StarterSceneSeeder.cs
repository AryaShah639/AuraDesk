using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Manager.Services;

public static class StarterSceneSeeder
{
    private const string SeedMarkerName = ".starters_v23_seeded";

    public static async Task EnsureFirstRunStartersAsync(LibraryManagerService service, bool forceReseed = false)
    {
        if (AppPaths.IsHermeticTestProfile && !forceReseed)
            return;

        string markerPath = Path.Combine(AppPaths.RootDir, SeedMarkerName);
        if (!forceReseed && File.Exists(markerPath))
            return;

        if (!forceReseed && service.Config.Wallpapers.Any(w => string.Equals(w.Author, "Field Studio", StringComparison.OrdinalIgnoreCase)))
        {
            File.WriteAllText(markerPath, "ok");
            return;
        }

        WallpaperItem? firstAdded = await CreateAndImportStarterAsync(
            service,
            title: "Field Horizon // Telemetry",
            primaryHex: "#FF5A36",
            secondaryHex: "#2AD88E",
            htmlBody: BuildHorizonCanvasHtml());

        _ = await CreateAndImportStarterAsync(
            service,
            title: "Cobalt Harmonic // Orbit",
            primaryHex: "#3898FF",
            secondaryHex: "#2AD88E",
            htmlBody: BuildHarmonicCanvasHtml());

        if (string.IsNullOrWhiteSpace(service.Config.DefaultWallpaperId) && firstAdded is not null)
            _ = await service.ActivateWallpaperAsync(firstAdded.Id);

        File.WriteAllText(markerPath, "ok");
    }

    private static async Task<WallpaperItem?> CreateAndImportStarterAsync(
        LibraryManagerService service,
        string title,
        string primaryHex,
        string secondaryHex,
        string htmlBody)
    {
        if (service.Config.Wallpapers.Any(w => string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase)))
            return null;

        string tempPkg = Path.Combine(Path.GetTempPath(), $"auradesk_starter_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempPkg);
        try
        {
            File.WriteAllText(Path.Combine(tempPkg, "auradesk.json"),
                $$"""{"title":"{{title}}","entryFile":"index.html","targetFps":60}""");
            File.WriteAllText(Path.Combine(tempPkg, "Properties.json"),
                $$"""
                {
                  "accentColor": { "type": "color", "text": "Signal Accent Hue", "value": "{{primaryHex}}" },
                  "motionSpeed": { "type": "slider", "text": "Sweep Velocity", "min": 10, "max": 100, "step": 5, "value": 45 },
                  "showGrid":    { "type": "checkbox", "text": "Precision Calibration Grid", "value": true }
                }
                """);
            File.WriteAllText(Path.Combine(tempPkg, "index.html"), htmlBody);

            string posterTmp = Path.Combine(tempPkg, "preview.png");
            RenderVectorPosterPng(posterTmp, primaryHex, secondaryHex);

            WallpaperItem? item = await service.ImportPackageDirectoryAsync(tempPkg);
            if (item is not null)
            {
                item.Author = "Field Studio";
                string installedPoster = Path.Combine(item.FolderPath, "preview.png");
                item.CustomPosterPath = installedPoster;
                File.Copy(installedPoster, AppPaths.GetPosterCachePath(item.Id), overwrite: true);
                service.SaveSettingsAndNotify();
            }
            return item;
        }
        finally
        {
            try { Directory.Delete(tempPkg, recursive: true); } catch { }
        }
    }

    private static void RenderVectorPosterPng(string outputPath, string accentHex, string secondaryHex)
    {
        const int w = 640, h = 400;
        Color accent = (Color)ColorConverter.ConvertFromString(accentHex);
        Color sec    = (Color)ColorConverter.ConvertFromString(secondaryHex);

        DrawingVisual dv = new();
        using (DrawingContext dc = dv.RenderOpen())
        {
            LinearGradientBrush bg = new(Color.FromRgb(11, 14, 19), Color.FromRgb(20, 26, 36), 35.0);
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

            Pen gridPen = new(new SolidColorBrush(Color.FromArgb(24, 150, 161, 176)), 1.0);
            for (int x = 40; x < w; x += 40) dc.DrawLine(gridPen, new Point(x, 0), new Point(x, h));
            for (int y = 40; y < h; y += 40) dc.DrawLine(gridPen, new Point(0, y), new Point(w, y));

            RadialGradientBrush glow = new(Color.FromArgb(95, accent.R, accent.G, accent.B), Colors.Transparent);
            dc.DrawEllipse(glow, null, new Point(w * 0.5, h * 0.54), 210, 130);

            Pen ringPen = new(new SolidColorBrush(Color.FromArgb(190, accent.R, accent.G, accent.B)), 2.0);
            Pen innerPen = new(new SolidColorBrush(Color.FromArgb(150, sec.R, sec.G, sec.B)), 1.5);
            dc.DrawEllipse(null, ringPen, new Point(w * 0.5, h * 0.5), 118, 118);
            dc.DrawEllipse(null, innerPen, new Point(w * 0.5, h * 0.5), 72, 72);
            dc.DrawLine(innerPen, new Point(80, h * 0.5), new Point(w - 80, h * 0.5));
        }

        RenderTargetBitmap rtb = new(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        PngBitmapEncoder enc = new();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using FileStream fs = File.Create(outputPath);
        enc.Save(fs);
    }

    private static string BuildHorizonCanvasHtml() => """
        <!DOCTYPE html><html><head><meta charset="utf-8">
        <style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0B0E13}</style></head>
        <body><canvas id="c"></canvas><script>
        const c=document.getElementById('c'),x=c.getContext('2d');
        let accent='#FF5A36',speed=0.45,grid=true,t=0;
        const resize=()=>{c.width=innerWidth;c.height=innerHeight;};addEventListener('resize',resize);resize();
        window.auraPropertyListener=(k,v)=>{
          if(k==='accentColor')accent=v;
          else if(k==='motionSpeed')speed=Math.max(0.1,parseFloat(v)/100);
          else if(k==='showGrid')grid=(String(v)==='true');
        };
        function draw(){
          t+=0.012*speed;x.fillStyle='#0B0E13';x.fillRect(0,0,c.width,c.height);
          if(grid){
            x.strokeStyle='rgba(150,161,176,0.06)';x.lineWidth=1;
            for(let gx=0;gx<c.width;gx+=48){x.beginPath();x.moveTo(gx,0);x.lineTo(gx,c.height);x.stroke();}
            for(let gy=0;gy<c.height;gy+=48){x.beginPath();x.moveTo(0,gy);x.lineTo(c.width,gy);x.stroke();}
          }
          for(let w=0;w<5;w++){
            x.beginPath();x.strokeStyle=w===0?accent:'rgba(42,216,142,'+(0.32-w*0.05)+')';
            x.lineWidth=w===0?2.2:1.2;
            for(let px=0;px<=c.width;px+=8){
              const py=c.height*0.56+Math.sin(px*0.0045+t+w*0.7)*(38+w*14)+Math.cos(px*0.002-t*0.6)*18;
              px===0?x.moveTo(px,py):x.lineTo(px,py);
            }
            x.stroke();
          }
          requestAnimationFrame(draw);
        }
        requestAnimationFrame(draw);
        </script></body></html>
        """;

    private static string BuildHarmonicCanvasHtml() => """
        <!DOCTYPE html><html><head><meta charset="utf-8">
        <style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0B0E13}</style></head>
        <body><canvas id="c"></canvas><script>
        const c=document.getElementById('c'),x=c.getContext('2d');
        let accent='#3898FF',speed=0.45,grid=true,t=0;
        const resize=()=>{c.width=innerWidth;c.height=innerHeight;};addEventListener('resize',resize);resize();
        window.auraPropertyListener=(k,v)=>{
          if(k==='accentColor')accent=v;
          else if(k==='motionSpeed')speed=Math.max(0.1,parseFloat(v)/100);
          else if(k==='showGrid')grid=(String(v)==='true');
        };
        function draw(){
          t+=0.01*speed;x.fillStyle='#0B0E13';x.fillRect(0,0,c.width,c.height);
          const cx=c.width*0.5,cy=c.height*0.5,r=Math.min(c.width,c.height)*0.28;
          if(grid){
            x.strokeStyle='rgba(150,161,176,0.08)';x.lineWidth=1;
            x.beginPath();x.arc(cx,cy,r,0,Math.PI*2);x.stroke();
            x.beginPath();x.arc(cx,cy,r*0.6,0,Math.PI*2);x.stroke();
          }
          x.beginPath();x.strokeStyle=accent;x.lineWidth=2;
          for(let a=0;a<=Math.PI*2.02;a+=0.02){
            const px=cx+Math.sin(3*a+t)*r,py=cy+Math.sin(2*a)*r*0.72;
            a===0?x.moveTo(px,py):x.lineTo(px,py);
          }
          x.stroke();requestAnimationFrame(draw);
        }
        requestAnimationFrame(draw);
        </script></body></html>
        """;
}