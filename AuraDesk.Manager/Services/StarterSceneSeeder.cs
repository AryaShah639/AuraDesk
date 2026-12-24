using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Manager.Services;

public static class StarterSceneSeeder
{
    private const string SeedMarkerName = ".starters_v311_seeded";

    public static async Task EnsureFirstRunStartersAsync(LibraryManagerService service, bool forceReseed = false)
    {
        if (AppPaths.IsHermeticTestProfile && !forceReseed)
            return;

        string markerPath = Path.Combine(AppPaths.RootDir, SeedMarkerName);
        if (!forceReseed && File.Exists(markerPath))
            return;

        service.ReloadFromDisk();
        bool upgradedExisting = false;

        // Backfill DefaultValue, Braun double-clock guard, and distinct starter posters on existing v3.0/v3.1 libraries
        foreach (WallpaperItem existing in service.Config.Wallpapers)
        {
            if (string.Equals(existing.Title, "Braun Studio Clock", StringComparison.OrdinalIgnoreCase) && !existing.SuppressDesktopClock)
            {
                existing.SuppressDesktopClock = true;
                upgradedExisting = true;
            }

            foreach (WallpaperPropertyDef prop in existing.Properties.Values)
            {
                if (string.IsNullOrEmpty(prop.DefaultValue) && !string.IsNullOrEmpty(prop.Value))
                {
                    prop.DefaultValue = prop.Value;
                    upgradedExisting = true;
                }
            }

            if (existing.Kind == WallpaperKind.Web && !string.IsNullOrWhiteSpace(existing.FolderPath) && Directory.Exists(existing.FolderPath))
            {
                (string pHex, string sHex)? colors = existing.Title switch
                {
                    var t when string.Equals(t, "Topographic Field", StringComparison.OrdinalIgnoreCase) => ("#FF5A36", "#2AD88E"),
                    var t when string.Equals(t, "Solaris Twilight", StringComparison.OrdinalIgnoreCase) => ("#F5A524", "#3898FF"),
                    var t when string.Equals(t, "Braun Studio Clock", StringComparison.OrdinalIgnoreCase) => ("#FF5A36", "#F3F1EA"),
                    var t when string.Equals(t, "Kinetic Dot Matrix", StringComparison.OrdinalIgnoreCase) => ("#3898FF", "#2AD88E"),
                    _ => null
                };

                if (colors is var (cPrimary, cSecondary))
                {
                    string previewPath = Path.Combine(existing.FolderPath, "preview.png");
                    RenderScenePosterPng(previewPath, existing.Title, cPrimary, cSecondary, w: 640, h: 400);
                    try { File.Copy(previewPath, AppPaths.GetPosterCachePath(existing.Id), overwrite: true); } catch { }
                    if (!string.Equals(existing.CustomPosterPath, previewPath, StringComparison.OrdinalIgnoreCase))
                    {
                        existing.CustomPosterPath = previewPath;
                        upgradedExisting = true;
                    }
                }
            }
        }

        if (upgradedExisting)
            service.SaveSettingsAndNotify();

        foreach (string legacyTitle in new[] { "Field Horizon // Telemetry", "Cobalt Harmonic // Orbit" })
        {
            WallpaperItem? old = service.Config.Wallpapers.FirstOrDefault(
                w => string.Equals(w.Title, legacyTitle, StringComparison.OrdinalIgnoreCase));
            if (old is not null)
                await service.DeleteWallpaperZeroLockAsync(old.Id, deleteLibraryFiles: true);
        }

        WallpaperItem? first = await SeedWebSceneAsync(
            service,
            title: "Topographic Field",
            primaryHex: "#FF5A36",
            secondaryHex: "#2AD88E",
            favorite: true,
            suppressDesktopClock: false,
            scaleLabel: "Contour Density",
            html: BuildTopographicWebGlHtml());

        _ = await SeedWebSceneAsync(
            service,
            title: "Solaris Twilight",
            primaryHex: "#F5A524",
            secondaryHex: "#3898FF",
            favorite: true,
            suppressDesktopClock: false,
            scaleLabel: "Sun Elevation",
            html: BuildSolarisWebGlHtml());

        _ = await SeedWebSceneAsync(
            service,
            title: "Braun Studio Clock",
            primaryHex: "#FF5A36",
            secondaryHex: "#F3F1EA",
            favorite: false,
            suppressDesktopClock: true,
            scaleLabel: "Dial Scale",
            html: BuildStudioClockHtml());

        _ = await SeedWebSceneAsync(
            service,
            title: "Kinetic Dot Matrix",
            primaryHex: "#3898FF",
            secondaryHex: "#2AD88E",
            favorite: false,
            suppressDesktopClock: false,
            scaleLabel: "Matrix Density",
            html: BuildDotMatrixHtml());

        _ = await SeedStillWallpaperAsync(service, "Obsidian Dunes");

        if (first is not null && string.IsNullOrWhiteSpace(service.Config.DefaultWallpaperId))
            _ = await service.ActivateWallpaperAsync(first.Id);

        File.WriteAllText(markerPath, "ok");
    }

    private static async Task<WallpaperItem?> SeedWebSceneAsync(
        LibraryManagerService service,
        string title,
        string primaryHex,
        string secondaryHex,
        bool favorite,
        bool suppressDesktopClock,
        string scaleLabel,
        string html)
    {
        if (service.Config.Wallpapers.Any(w => string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase)))
            return null;

        string tempPkg = Path.Combine(Path.GetTempPath(), $"auradesk_v3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempPkg);
        try
        {
            string suppressJson = suppressDesktopClock ? "true" : "false";
            File.WriteAllText(Path.Combine(tempPkg, "auradesk.json"),
                $$"""{"title":"{{title}}","entryFile":"index.html","targetFps":60,"suppressDesktopClock":{{suppressJson}}}""");

            File.WriteAllText(Path.Combine(tempPkg, "Properties.json"),
                $$"""
                {
                  "accentColor": { "type": "color", "text": "Accent Color", "value": "{{primaryHex}}" },
                  "motionSpeed": { "type": "slider", "text": "Motion Speed", "min": 10, "max": 100, "step": 5, "value": 45 },
                  "detailScale": { "type": "slider", "text": "{{scaleLabel}}", "min": 20, "max": 100, "step": 5, "value": 55 }
                }
                """);

            File.WriteAllText(Path.Combine(tempPkg, "index.html"), html);

            string posterTmp = Path.Combine(tempPkg, "preview.png");
            RenderScenePosterPng(posterTmp, title, primaryHex, secondaryHex, w: 640, h: 400);

            WallpaperItem? item = await service.ImportPackageDirectoryAsync(tempPkg);
            if (item is not null)
            {
                string installedPoster = Path.Combine(item.FolderPath, "preview.png");
                File.Copy(installedPoster, AppPaths.GetPosterCachePath(item.Id), overwrite: true);
                _ = service.MutateWallpaper(item.Id, w =>
                {
                    w.Author = "Built-in";
                    w.IsFavorite = favorite;
                    w.SuppressDesktopClock = suppressDesktopClock;
                    w.CustomPosterPath = installedPoster;
                });
            }
            return item;
        }
        finally
        {
            try { Directory.Delete(tempPkg, recursive: true); } catch { }
        }
    }

    private static async Task<WallpaperItem?> SeedStillWallpaperAsync(LibraryManagerService service, string title)
    {
        if (service.Config.Wallpapers.Any(w => string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase)))
            return null;

        string tmpImg = Path.Combine(Path.GetTempPath(), $"auradesk_still_{Guid.NewGuid():N}.png");
        try
        {
            RenderScenePosterPng(tmpImg, title, "#FF5A36", "#3898FF", w: 2560, h: 1600, isDunesLandscape: true);
            WallpaperItem item = await service.ImportMediaFileAsync(tmpImg);
            _ = service.MutateWallpaper(item.Id, w =>
            {
                w.Title = title;
                w.Author = "Built-in";
            });
            return item;
        }
        finally
        {
            try { File.Delete(tmpImg); } catch { }
        }
    }

    private static void RenderScenePosterPng(string outputPath, string title, string primaryHex, string secondaryHex, int w, int h, bool isDunesLandscape = false)
    {
        Color c1 = (Color)ColorConverter.ConvertFromString(primaryHex);
        Color c2 = (Color)ColorConverter.ConvertFromString(secondaryHex);

        DrawingVisual dv = new();
        using (DrawingContext dc = dv.RenderOpen())
        {
            LinearGradientBrush sky = new(Color.FromRgb(10, 13, 19), Color.FromRgb(22, 29, 42), 90.0);
            dc.DrawRectangle(sky, null, new Rect(0, 0, w, h));

            RadialGradientBrush sunGlow = new(Color.FromArgb(isDunesLandscape ? (byte)135 : (byte)95, c1.R, c1.G, c1.B), Colors.Transparent);
            dc.DrawEllipse(sunGlow, null, new Point(w * 0.52, h * (isDunesLandscape ? 0.62 : 0.5)), w * 0.36, h * 0.38);

            if (isDunesLandscape)
            {
                for (int layer = 0; layer < 4; layer++)
                {
                    double baseY = h * (0.56 + layer * 0.11);
                    StreamGeometry ridge = new();
                    using (StreamGeometryContext gc = ridge.Open())
                    {
                        gc.BeginFigure(new Point(0, h), true, true);
                        gc.LineTo(new Point(0, baseY), false, false);
                        gc.BezierTo(new Point(w * 0.28, baseY - h * 0.08), new Point(w * 0.65, baseY + h * 0.06), new Point(w, baseY - h * 0.04), false, true);
                        gc.LineTo(new Point(w, h), false, false);
                    }
                    byte shade = (byte)(24 - layer * 5);
                    dc.DrawGeometry(new SolidColorBrush(Color.FromRgb((byte)(shade - 4), shade, (byte)(shade + 8))), null, ridge);
                }
            }
            else if (title.Contains("Clock", StringComparison.OrdinalIgnoreCase))
            {
                Point ctr = new(w * 0.5, h * 0.5);
                double r = h * 0.31;
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(17, 22, 30)), new Pen(new SolidColorBrush(Color.FromRgb(56, 68, 86)), 2), ctr, r, r);
                dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(243, 241, 234)), 3.2), ctr, new Point(ctr.X - r * 0.42, ctr.Y - r * 0.38));
                dc.DrawLine(new Pen(new SolidColorBrush(c1), 2.2), ctr, new Point(ctr.X + r * 0.62, ctr.Y - r * 0.48));
                dc.DrawEllipse(new SolidColorBrush(c1), null, ctr, 5, 5);
            }
            else if (title.Contains("Matrix", StringComparison.OrdinalIgnoreCase))
            {
                SolidColorBrush activeDot = new(Color.FromArgb(225, c1.R, c1.G, c1.B));
                SolidColorBrush secDot    = new(Color.FromArgb(180, c2.R, c2.G, c2.B));
                SolidColorBrush dimDot    = new(Color.FromArgb(75, 140, 155, 176));
                double cx = w * 0.5, cy = h * 0.5;
                int step = Math.Max(18, w / 18);
                for (int py = step; py < h; py += step)
                {
                    for (int px = step; px < w; px += step)
                    {
                        double dist = Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy)) / (h * 0.42);
                        double wave = Math.Cos(dist * 5.2);
                        double rad = wave > 0.35 ? 4.2 : (wave > -0.1 ? 2.6 : 1.7);
                        Brush b = wave > 0.35 ? activeDot : (wave > -0.1 ? secDot : dimDot);
                        dc.DrawEllipse(b, null, new Point(px, py), rad, rad);
                    }
                }
            }
            else if (title.Contains("Solaris", StringComparison.OrdinalIgnoreCase))
            {
                double horizonY = h * 0.58;
                Point sunCtr = new(w * 0.5, horizonY - h * 0.08);
                double sunR = h * 0.20;
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(220, c1.R, c1.G, c1.B)), null, sunCtr, sunR, sunR);
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(10, 15, 24)), null, new Rect(0, horizonY, w, h - horizonY));
                Pen reflPen = new(new SolidColorBrush(Color.FromArgb(175, c1.R, c1.G, c1.B)), 2.2);
                for (int s = 1; s <= 6; s++)
                {
                    double ry = horizonY + s * (h * 0.048);
                    double span = sunR * (1.05 - s * 0.12);
                    dc.DrawLine(reflPen, new Point(sunCtr.X - span, ry), new Point(sunCtr.X + span, ry));
                }
            }
            else
            {
                Pen p1 = new(new SolidColorBrush(Color.FromArgb(185, c1.R, c1.G, c1.B)), 2.0);
                Pen p2 = new(new SolidColorBrush(Color.FromArgb(135, c2.R, c2.G, c2.B)), 1.5);
                for (int ring = 1; ring <= 4; ring++)
                    dc.DrawEllipse(null, ring % 2 == 1 ? p1 : p2, new Point(w * 0.5, h * 0.52), ring * (w * 0.075), ring * (h * 0.085));
            }
        }

        RenderTargetBitmap rtb = new(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        PngBitmapEncoder enc = new();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using FileStream fs = File.Create(outputPath);
        enc.Save(fs);
    }

    private static string BuildTopographicWebGlHtml() => """
        <!DOCTYPE html><html><head><meta charset="utf-8">
        <style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0B0E13}</style></head>
        <body><canvas id="g"></canvas><script>
        const cv=document.getElementById('g'),gl=cv.getContext('webgl2',{antialias:false,depth:false});
        let col=[1.0,0.35,0.21],spd=0.45,scl=0.55,t0=performance.now();
        const parseCol=s=>{
          const d=document.createElement('div');d.style.color=s;document.body.appendChild(d);
          const m=getComputedStyle(d).color.match(/\d+/g);d.remove();
          if(m)col=[+m[0]/255,+m[1]/255,+m[2]/255];
        };
        window.auraPropertyListener=(k,v)=>{
          if(k==='accentColor')parseCol(v);
          else if(k==='motionSpeed')spd=Math.max(0.08,parseFloat(v)/100);
          else if(k==='detailScale')scl=Math.max(0.15,parseFloat(v)/100);
        };
        const vs=`#version 300 es
        in vec2 p;void main(){gl_Position=vec4(p,0,1);}`;
        const fs=`#version 300 es
        precision highp float;
        uniform vec2 uR;uniform float uT,uS;uniform vec3 uC;out vec4 o;
        float h(vec2 p){return fract(sin(dot(p,vec2(127.1,311.7)))*43758.5453);}
        float n(vec2 p){vec2 i=floor(p),f=fract(p),u=f*f*(3.-2.*f);
          return mix(mix(h(i),h(i+vec2(1,0)),u.x),mix(h(i+vec2(0,1)),h(i+vec2(1,1)),u.x),u.y);}
        float fbm(vec2 p){float v=0.,a=.5;for(int i=0;i<4;i++){v+=a*n(p);p*=2.03;a*=.5;}return v;}
        void main(){
          vec2 uv=(gl_FragCoord.xy-.5*uR)/min(uR.x,uR.y);
          float e=fbm(uv*(2.2+uS*3.8)+vec2(uT*.12,-uT*.08));
          float lines=abs(fract(e*14.)-.5);
          float iso=smoothstep(.09,.015,lines);
          float major=smoothstep(.04,.008,abs(fract(e*3.5)-.5));
          vec3 bg=mix(vec3(.043,.055,.075),vec3(.078,.102,.138),uv.y+.5);
          vec3 c=bg+uC*(major*.68+iso*.18)+vec3(.16,.84,.55)*(iso*.14);
          c+=(h(gl_FragCoord.xy+uT)-.5)/255.;
          o=vec4(c,1);
        }`;
        const sh=(t,s)=>{const x=gl.createShader(t);gl.shaderSource(x,s);gl.compileShader(x);return x;};
        const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);
        const bf=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,bf);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,3,-1,-1,3]),gl.STATIC_DRAW);
        gl.enableVertexAttribArray(0);gl.vertexAttribPointer(0,2,gl.FLOAT,false,0,0);
        const uR=gl.getUniformLocation(pr,'uR'),uT=gl.getUniformLocation(pr,'uT'),uS=gl.getUniformLocation(pr,'uS'),uC=gl.getUniformLocation(pr,'uC');
        const rz=()=>{cv.width=innerWidth;cv.height=innerHeight;gl.viewport(0,0,cv.width,cv.height);};addEventListener('resize',rz);rz();
        function frame(now){
          gl.uniform2f(uR,cv.width,cv.height);gl.uniform1f(uT,(now-t0)*0.001*spd);gl.uniform1f(uS,scl);gl.uniform3fv(uC,col);
          gl.drawArrays(gl.TRIANGLES,0,3);requestAnimationFrame(frame);
        }
        requestAnimationFrame(frame);
        </script></body></html>
        """;

    private static string BuildSolarisWebGlHtml() => """
        <!DOCTYPE html><html><head><meta charset="utf-8">
        <style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0B0E13}</style></head>
        <body><canvas id="g"></canvas><script>
        const cv=document.getElementById('g'),gl=cv.getContext('webgl2',{antialias:false,depth:false});
        let col=[0.96,0.65,0.14],spd=0.45,elev=0.55,t0=performance.now();
        const parseCol=s=>{
          const d=document.createElement('div');d.style.color=s;document.body.appendChild(d);
          const m=getComputedStyle(d).color.match(/\d+/g);d.remove();
          if(m)col=[+m[0]/255,+m[1]/255,+m[2]/255];
        };
        window.auraPropertyListener=(k,v)=>{
          if(k==='accentColor')parseCol(v);
          else if(k==='motionSpeed')spd=Math.max(0.08,parseFloat(v)/100);
          else if(k==='detailScale')elev=Math.max(0.15,parseFloat(v)/100);
        };
        const vs=`#version 300 es
        in vec2 p;void main(){gl_Position=vec4(p,0,1);}`;
        const fs=`#version 300 es
        precision highp float;
        uniform vec2 uR;uniform float uT,uE;uniform vec3 uC;out vec4 o;
        float h(vec2 p){return fract(sin(dot(p,vec2(91.7,241.3)))*43758.54);}
        void main(){
          vec2 uv=(gl_FragCoord.xy-.5*uR)/uR.y;
          float hy=-.08+(uE-.5)*.22;
          vec2 sun=vec2(0.,hy+.09);
          float d=length(uv-sun);
          vec3 sky=mix(vec3(.07,.10,.16),vec3(.035,.045,.07),clamp(uv.y+.5,0.,1.));
          sky+=uC*(.26/(d*3.4+.12));
          float disc=smoothstep(.125,.118,d);
          float scan=step(.18,fract((uv.y-sun.y)*42.));
          vec3 c=sky+uC*disc*mix(1.,scan,smoothstep(sun.y+.04,sun.y-.11,uv.y));
          if(uv.y<hy){
            float depth=hy-uv.y;
            float wave=sin(uv.x*28./(depth+.04)+uT*3.2)*sin(depth*65.-uT*2.4);
            float refl=exp(-abs(uv.x+wave*.035)*7.5)*exp(-depth*3.2);
            c=mix(vec3(.028,.038,.058),uC*.85,clamp(refl*.75,0.,1.));
          }
          c+=(h(gl_FragCoord.xy+uT)-.5)/255.;
          o=vec4(c,1);
        }`;
        const sh=(t,s)=>{const x=gl.createShader(t);gl.shaderSource(x,s);gl.compileShader(x);return x;};
        const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);
        const bf=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,bf);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,3,-1,-1,3]),gl.STATIC_DRAW);
        gl.enableVertexAttribArray(0);gl.vertexAttribPointer(0,2,gl.FLOAT,false,0,0);
        const uR=gl.getUniformLocation(pr,'uR'),uT=gl.getUniformLocation(pr,'uT'),uE=gl.getUniformLocation(pr,'uE'),uC=gl.getUniformLocation(pr,'uC');
        const rz=()=>{cv.width=innerWidth;cv.height=innerHeight;gl.viewport(0,0,cv.width,cv.height);};addEventListener('resize',rz);rz();
        function frame(now){
          gl.uniform2f(uR,cv.width,cv.height);gl.uniform1f(uT,(now-t0)*0.001*spd);gl.uniform1f(uE,elev);gl.uniform3fv(uC,col);
          gl.drawArrays(gl.TRIANGLES,0,3);requestAnimationFrame(frame);
        }
        requestAnimationFrame(frame);
        </script></body></html>
        """;

    private static string BuildStudioClockHtml() => """
        <!DOCTYPE html><html><head><meta charset="utf-8">
        <style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0D1117}</style></head>
        <body><canvas id="c"></canvas><script>
        const c=document.getElementById('c'),x=c.getContext('2d');
        let accent='#FF5A36',scl=0.55;
        const rz=()=>{c.width=innerWidth;c.height=innerHeight;};addEventListener('resize',rz);rz();
        window.auraPropertyListener=(k,v)=>{if(k==='accentColor')accent=v;else if(k==='detailScale')scl=Math.max(0.25,parseFloat(v)/100);};
        function draw(){
          x.fillStyle='#0D1117';x.fillRect(0,0,c.width,c.height);
          const cx=c.width*.5,cy=c.height*.5,r=Math.min(c.width,c.height)*(.18+scl*.18);
          x.beginPath();x.arc(cx,cy,r+14,0,Math.PI*2);x.fillStyle='#141A24';x.fill();
          x.lineWidth=1.5;x.strokeStyle='#283344';x.stroke();
          for(let i=0;i<60;i++){
            const a=(i*6-90)*Math.PI/180,maj=i%5===0;
            x.beginPath();x.moveTo(cx+Math.cos(a)*(r-(maj?14:6)),cy+Math.sin(a)*(r-(maj?14:6)));
            x.lineTo(cx+Math.cos(a)*r,cy+Math.sin(a)*r);
            x.strokeStyle=maj?'#B0BAC9':'#374458';x.lineWidth=maj?2.2:1;x.stroke();
          }
          const d=new Date(),sec=d.getSeconds()+d.getMilliseconds()/1000,min=d.getMinutes()+sec/60,hr=(d.getHours()%12)+min/60;
          const hand=(ang,len,w,col)=>{
            x.beginPath();x.moveTo(cx-Math.cos(ang)*16,cy-Math.sin(ang)*16);
            x.lineTo(cx+Math.cos(ang)*len,cy+Math.sin(ang)*len);
            x.strokeStyle=col;x.lineWidth=w;x.lineCap='round';x.stroke();
          };
          hand((hr*30-90)*Math.PI/180,r*.54,4.5,'#F3F1EA');
          hand((min*6-90)*Math.PI/180,r*.78,3.2,'#F3F1EA');
          hand((sec*6-90)*Math.PI/180,r*.86,1.8,accent);
          x.beginPath();x.arc(cx,cy,5.5,0,Math.PI*2);x.fillStyle=accent;x.fill();
          requestAnimationFrame(draw);
        }
        requestAnimationFrame(draw);
        </script></body></html>
        """;

    private static string BuildDotMatrixHtml() => """
        <!DOCTYPE html><html><head><meta charset="utf-8">
        <style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0B0E13}</style></head>
        <body><canvas id="c"></canvas><script>
        const c=document.getElementById('c'),x=c.getContext('2d');
        let accent='#3898FF',spd=0.45,dens=0.55,t=0;
        const rz=()=>{c.width=innerWidth;c.height=innerHeight;};addEventListener('resize',rz);rz();
        window.auraPropertyListener=(k,v)=>{
          if(k==='accentColor')accent=v;
          else if(k==='motionSpeed')spd=Math.max(0.1,parseFloat(v)/100);
          else if(k==='detailScale')dens=Math.max(0.2,parseFloat(v)/100);
        };
        function draw(){
          t+=0.025*spd;x.fillStyle='#0B0E13';x.fillRect(0,0,c.width,c.height);
          const step=Math.round(46-dens*22),cx=c.width*.5,cy=c.height*.5;
          for(let py=step;py<c.height;py+=step){
            for(let px=step;px<c.width;px+=step){
              const dist=Math.hypot(px-cx,py-cy)*0.012;
              const w=(Math.sin(dist-t)+Math.cos((px-py)*0.006+t*.7))*.5;
              const act=Math.max(0,w);
              x.beginPath();x.arc(px,py,1.3+act*2.6,0,Math.PI*2);
              x.fillStyle=act>0.42?accent:'rgba(140,155,176,'+(0.12+act*0.35)+')';
              x.fill();
            }
          }
          requestAnimationFrame(draw);
        }
        requestAnimationFrame(draw);
        </script></body></html>
        """;
}
