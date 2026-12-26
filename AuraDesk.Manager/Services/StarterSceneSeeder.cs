using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AuraDesk.Shared.Import;
using AuraDesk.Shared.Models;
using AuraDesk.Shared.Paths;

namespace AuraDesk.Manager.Services;

public static class StarterSceneSeeder
{
    private const string SeedMarkerName = ".starters_v314_webgl_fix";

    private sealed record StarterSpec(
        string Title,
        string PrimaryHex,
        string SecondaryHex,
        bool Favorite,
        bool SuppressClock,
        bool IsInteractive,
        bool IncludeMotionSpeed,
        string ScaleLabel,
        Func<string> BuildHtml);

    private static StarterSpec[] GetBuiltInSpecs() =>
    [
        new("Topographic Field",  "#FF5A36", "#2AD88E", true,  false, true,  true,  "Contour Density", BuildTopographicWebGlHtml),
        new("Solaris Twilight",   "#F5A524", "#3898FF", true,  false, true,  true,  "Sun Elevation",   BuildSolarisWebGlHtml),
        new("Braun Studio Clock", "#FF5A36", "#F3F1EA", false, true,  false, false, "Dial Scale",      BuildStudioClockHtml),
        new("Kinetic Dot Matrix", "#3898FF", "#2AD88E", false, false, true,  true,  "Matrix Density",  BuildDotMatrixHtml)
    ];

    public static async Task EnsureFirstRunStartersAsync(LibraryManagerService service, bool forceReseed = false)
    {
        if (AppPaths.IsHermeticTestProfile && !forceReseed)
            return;

        string markerPath = Path.Combine(AppPaths.RootDir, SeedMarkerName);
        if (!forceReseed && File.Exists(markerPath))
            return;

        service.ReloadFromDisk();
        StarterSpec[] specs = GetBuiltInSpecs();
        bool upgradedExisting = false;

        foreach (WallpaperItem existing in service.Config.Wallpapers)
        {
            foreach (WallpaperPropertyDef prop in existing.Properties.Values)
            {
                if (string.IsNullOrEmpty(prop.DefaultValue) && !string.IsNullOrEmpty(prop.Value))
                {
                    prop.DefaultValue = prop.Value;
                    upgradedExisting = true;
                }
            }

            if (existing.Kind != WallpaperKind.Web || string.IsNullOrWhiteSpace(existing.FolderPath) || !Directory.Exists(existing.FolderPath))
                continue;

            StarterSpec? match = specs.FirstOrDefault(s => string.Equals(s.Title, existing.Title, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                WritePackageFiles(existing.FolderPath, match);
                upgradedExisting = true;

                string previewPath = Path.Combine(existing.FolderPath, "preview.png");
                RenderScenePosterPng(previewPath, match.Title, match.PrimaryHex, match.SecondaryHex, w: 640, h: 400);
                try { File.Copy(previewPath, AppPaths.GetPosterCachePath(existing.Id), overwrite: true); } catch { }

                if (!string.Equals(existing.CustomPosterPath, previewPath, StringComparison.OrdinalIgnoreCase))
                    existing.CustomPosterPath = previewPath;
                if (existing.IsInteractive != match.IsInteractive)
                    existing.IsInteractive = match.IsInteractive;
                if (match.SuppressClock && !existing.SuppressDesktopClock)
                    existing.SuppressDesktopClock = true;
                if (!match.IncludeMotionSpeed)
                    _ = existing.Properties.Remove("motionSpeed");
            }
            else if (!existing.IsInteractive && ManifestLoader.DetectWebInteractivity(existing.FolderPath, existing.EntryFile))
            {
                existing.IsInteractive = true;
                upgradedExisting = true;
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

        WallpaperItem? first = null;
        foreach (StarterSpec spec in specs)
        {
            WallpaperItem? seeded = await SeedWebSceneAsync(service, spec);
            first ??= seeded;
        }

        _ = await SeedStillWallpaperAsync(service, "Obsidian Dunes");

        if (first is not null && string.IsNullOrWhiteSpace(service.Config.DefaultWallpaperId))
            _ = await service.ActivateWallpaperAsync(first.Id);
        else if (upgradedExisting && !string.IsNullOrWhiteSpace(service.Config.DefaultWallpaperId))
            _ = await service.ActivateWallpaperAsync(service.Config.DefaultWallpaperId);

        File.WriteAllText(markerPath, "ok");
    }

    private static void WritePackageFiles(string targetDir, StarterSpec spec)
    {
        string suppressJson = spec.SuppressClock ? "true" : "false";
        string interactiveJson = spec.IsInteractive ? "true" : "false";

        File.WriteAllText(
            Path.Combine(targetDir, "auradesk.json"),
            "{\"title\":\"" + spec.Title + "\",\"entryFile\":\"index.html\",\"targetFps\":60,\"suppressDesktopClock\":" + suppressJson + ",\"isInteractive\":" + interactiveJson + "}");

        string propsJson = spec.IncludeMotionSpeed
            ? "{\n" +
              "  \"accentColor\": { \"type\": \"color\", \"text\": \"Accent Color\", \"value\": \"" + spec.PrimaryHex + "\" },\n" +
              "  \"motionSpeed\": { \"type\": \"slider\", \"text\": \"Motion Speed\", \"min\": 10, \"max\": 100, \"step\": 5, \"value\": 45 },\n" +
              "  \"detailScale\": { \"type\": \"slider\", \"text\": \"" + spec.ScaleLabel + "\", \"min\": 20, \"max\": 100, \"step\": 5, \"value\": 55 }\n" +
              "}"
            : "{\n" +
              "  \"accentColor\": { \"type\": \"color\", \"text\": \"Accent Color\", \"value\": \"" + spec.PrimaryHex + "\" },\n" +
              "  \"detailScale\": { \"type\": \"slider\", \"text\": \"" + spec.ScaleLabel + "\", \"min\": 20, \"max\": 100, \"step\": 5, \"value\": 55 }\n" +
              "}";

        File.WriteAllText(Path.Combine(targetDir, "Properties.json"), propsJson);
        File.WriteAllText(Path.Combine(targetDir, "index.html"), spec.BuildHtml());
    }

    private static async Task<WallpaperItem?> SeedWebSceneAsync(LibraryManagerService service, StarterSpec spec)
    {
        if (service.Config.Wallpapers.Any(w => string.Equals(w.Title, spec.Title, StringComparison.OrdinalIgnoreCase)))
            return null;

        string tempPkg = Path.Combine(Path.GetTempPath(), $"auradesk_v3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempPkg);
        try
        {
            WritePackageFiles(tempPkg, spec);

            string posterTmp = Path.Combine(tempPkg, "preview.png");
            RenderScenePosterPng(posterTmp, spec.Title, spec.PrimaryHex, spec.SecondaryHex, w: 640, h: 400);

            WallpaperItem? item = await service.ImportPackageDirectoryAsync(tempPkg);
            if (item is not null)
            {
                string installedPoster = Path.Combine(item.FolderPath, "preview.png");
                File.Copy(installedPoster, AppPaths.GetPosterCachePath(item.Id), overwrite: true);
                _ = service.MutateWallpaper(item.Id, w =>
                {
                    w.Author = "Built-in";
                    w.IsFavorite = spec.Favorite;
                    w.SuppressDesktopClock = spec.SuppressClock;
                    w.IsInteractive = spec.IsInteractive;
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

    public static string BuildTopographicWebGlHtml() =>
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\">" +
        "<style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0B0E13}</style></head>" +
        "<body><canvas id=\"g\"></canvas><script>" +
        "const cv=document.getElementById('g'),gl=cv.getContext('webgl2',{antialias:false,depth:false});" +
        "let col=[1.0,0.35,0.21],spd=0.45,scl=0.55,t0=performance.now(),lastNow=t0;" +
        "let tx=0.5,ty=0.5,mx=0.5,my=0.5,mActive=false,mStrength=0,lastMoveAt=0;" +
        "const parseCol=s=>{const d=document.createElement('div');d.style.color=s;document.body.appendChild(d);const m=getComputedStyle(d).color.match(/\\d+/g);d.remove();if(m)col=[+m[0]/255,+m[1]/255,+m[2]/255];};" +
        "window.auraPropertyListener=(k,v)=>{if(k==='accentColor')parseCol(v);else if(k==='motionSpeed')spd=Math.max(0.08,parseFloat(v)/100);else if(k==='detailScale')scl=Math.max(0.15,parseFloat(v)/100);};" +
        "window.auraCursorListener=(x,y,nx,ny,act)=>{mActive=act;if(act){if(!mStrength){mx=nx;my=1-ny;}tx=nx;ty=1-ny;lastMoveAt=performance.now();}};" +
        "const vs='#version 300 es\\nin vec2 p;void main(){gl_Position=vec4(p,0,1);}';" +
        "const fs='#version 300 es\\nprecision highp float;\\nuniform vec2 uR,uM;uniform float uT,uS,uMA;uniform vec3 uC;out vec4 o;\\n" +
        "float h(vec2 p){return fract(sin(dot(p,vec2(127.1,311.7)))*43758.5453);}\\n" +
        "float n(vec2 p){vec2 i=floor(p),f=fract(p),u=f*f*(3.-2.*f);return mix(mix(h(i),h(i+vec2(1,0)),u.x),mix(h(i+vec2(0,1)),h(i+vec2(1,1)),u.x),u.y);}\\n" +
        "float fbm(vec2 p){float v=0.,a=.5;for(int i=0;i<4;i++){v+=a*n(p);p*=2.03;a*=.5;}return v;}\\n" +
        "void main(){\\n" +
        "  float minDim=min(uR.x,uR.y);\\n" +
        "  vec2 uv=(gl_FragCoord.xy-.5*uR)/minDim;\\n" +
        "  vec2 mUv=(uM*uR-.5*uR)/minDim;\\n" +
        "  vec2 d=uv-mUv;\\n" +
        "  float swell=uMA*0.17*exp(-dot(d,d)*15.0);\\n" +
        "  float e=fbm(uv*(2.2+uS*3.8)+vec2(uT*.12,-uT*.08))+swell;\\n" +
        "  float lines=abs(fract(e*14.)-.5);\\n" +
        "  float iso=smoothstep(.09,.015,lines);\\n" +
        "  float major=smoothstep(.04,.008,abs(fract(e*3.5)-.5));\\n" +
        "  vec3 bg=mix(vec3(.043,.055,.075),vec3(.078,.102,.138),uv.y+.5);\\n" +
        "  vec3 c=bg+uC*(major*.68+iso*.18)+vec3(.16,.84,.55)*(iso*.14);\\n" +
        "  c+=(h(gl_FragCoord.xy+uT)-.5)/255.;\\n" +
        "  o=vec4(c,1);\\n" +
        "}';" +
        "const sh=(t,s)=>{const x=gl.createShader(t);gl.shaderSource(x,s);gl.compileShader(x);return x;};" +
        "const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);" +
        "const bf=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,bf);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,3,-1,-1,3]),gl.STATIC_DRAW);" +
        "gl.enableVertexAttribArray(0);gl.vertexAttribPointer(0,2,gl.FLOAT,false,0,0);" +
        "const uR=gl.getUniformLocation(pr,'uR'),uT=gl.getUniformLocation(pr,'uT'),uS=gl.getUniformLocation(pr,'uS'),uC=gl.getUniformLocation(pr,'uC'),uM=gl.getUniformLocation(pr,'uM'),uMA=gl.getUniformLocation(pr,'uMA');" +
        "const rz=()=>{cv.width=innerWidth;cv.height=innerHeight;gl.viewport(0,0,cv.width,cv.height);};addEventListener('resize',rz);rz();" +
        "function frame(now){" +
        "  const dt=Math.min(0.08,(now-lastNow)*0.001);lastNow=now;" +
        "  const idleSec=(now-lastMoveAt)*0.001;" +
        "  const target=mActive?(idleSec>2.2?0.32:1.0):0.0;" +
        "  mStrength+=(target-mStrength)*Math.min(1,dt*4.5);" +
        "  mx+=(tx-mx)*Math.min(1,dt*8.5);my+=(ty-my)*Math.min(1,dt*8.5);" +
        "  gl.uniform2f(uR,cv.width,cv.height);gl.uniform1f(uT,(now-t0)*0.001*spd);gl.uniform1f(uS,scl);gl.uniform3fv(uC,col);gl.uniform2f(uM,mx,my);gl.uniform1f(uMA,mStrength);" +
        "  gl.drawArrays(gl.TRIANGLES,0,3);requestAnimationFrame(frame);" +
        "}" +
        "requestAnimationFrame(frame);</script></body></html>";

    public static string BuildSolarisWebGlHtml() =>
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\">" +
        "<style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0B0E13}</style></head>" +
        "<body><canvas id=\"g\"></canvas><script>" +
        "const cv=document.getElementById('g'),gl=cv.getContext('webgl2',{antialias:false,depth:false});" +
        "let col=[0.96,0.65,0.14],spd=0.45,elev=0.55,t0=performance.now(),lastNow=t0;" +
        "let tx=0.5,ty=0.25,wx=0.5,wy=0.25,stir=0,prevNx=0.5,wasAct=false;" +
        "const parseCol=s=>{const d=document.createElement('div');d.style.color=s;document.body.appendChild(d);const m=getComputedStyle(d).color.match(/\\d+/g);d.remove();if(m)col=[+m[0]/255,+m[1]/255,+m[2]/255];};" +
        "window.auraPropertyListener=(k,v)=>{if(k==='accentColor')parseCol(v);else if(k==='motionSpeed')spd=Math.max(0.08,parseFloat(v)/100);else if(k==='detailScale')elev=Math.max(0.15,parseFloat(v)/100);};" +
        "window.auraCursorListener=(x,y,nx,ny,act)=>{" +
        "  const glY=1-ny;const hy=0.42+(elev-0.5)*0.22;" +
        "  if(act&&glY<hy){" +
        "    const d=wasAct?Math.hypot(nx-prevNx,glY-ty):0;" +
        "    tx=nx;ty=glY;prevNx=nx;wasAct=true;" +
        "    stir=Math.min(1.0,stir+Math.min(0.32,d*8.5+0.03));" +
        "  }else{wasAct=false;}" +
        "};" +
        "const vs='#version 300 es\\nin vec2 p;void main(){gl_Position=vec4(p,0,1);}';" +
        "const fs='#version 300 es\\nprecision highp float;\\nuniform vec2 uR,uW;uniform float uT,uE,uWA;uniform vec3 uC;out vec4 o;\\n" +
        "float h(vec2 p){return fract(sin(dot(p,vec2(91.7,241.3)))*43758.54);}\\n" +
        "void main(){\\n" +
        "  vec2 uv=(gl_FragCoord.xy-.5*uR)/uR.y;\\n" +
        "  float hy=-.08+(uE-.5)*.22;\\n" +
        "  vec2 sun=vec2(0.,hy+.09);\\n" +
        "  float d=length(uv-sun);\\n" +
        "  vec3 sky=mix(vec3(.07,.10,.16),vec3(.035,.045,.07),clamp(uv.y+.5,0.,1.));\\n" +
        "  sky+=uC*(.26/(d*3.4+.12));\\n" +
        "  float disc=smoothstep(.125,.118,d);\\n" +
        "  float scan=step(.18,fract((uv.y-sun.y)*42.));\\n" +
        "  vec3 c=sky+uC*disc*mix(1.,scan,smoothstep(sun.y+.04,sun.y-.11,uv.y));\\n" +
        "  if(uv.y<hy){\\n" +
        "    float depth=hy-uv.y;\\n" +
        "    float wave=sin(uv.x*28./(depth+.04)+uT*3.2)*sin(depth*65.-uT*2.4);\\n" +
        "    float wakeX=0.,glint=0.;\\n" +
        "    if(uWA>0.002){\\n" +
        "      vec2 cUv=(uW*uR-.5*uR)/uR.y;\\n" +
        "      float cDepth=max(0.012,hy-cUv.y);\\n" +
        "      float z=1./(depth+.04),cz=1./(cDepth+.04);\\n" +
        "      vec2 pPlane=vec2(uv.x*z*.32,z*.18);\\n" +
        "      vec2 cPlane=vec2(cUv.x*cz*.32,cz*.18);\\n" +
        "      float r=length(pPlane-cPlane);\\n" +
        "      float env=uWA*exp(-r*1.85)*smoothstep(0.0,0.03,depth);\\n" +
        "      float rip=sin(r*16.0-uT*5.4)*env;\\n" +
        "      wakeX=rip*0.042;\\n" +
        "      glint=max(0.,rip)*0.34*exp(-depth*2.2);\\n" +
        "    }\\n" +
        "    float refl=exp(-abs(uv.x+wave*.035+wakeX)*7.5)*exp(-depth*3.2);\\n" +
        "    c=mix(vec3(.028,.038,.058),uC*.85,clamp(refl*.75+glint,0.,1.));\\n" +
        "  }\\n" +
        "  c+=(h(gl_FragCoord.xy+uT)-.5)/255.;\\n" +
        "  o=vec4(c,1);\\n" +
        "}';" +
        "const sh=(t,s)=>{const x=gl.createShader(t);gl.shaderSource(x,s);gl.compileShader(x);return x;};" +
        "const pr=gl.createProgram();gl.attachShader(pr,sh(gl.VERTEX_SHADER,vs));gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,fs));gl.linkProgram(pr);gl.useProgram(pr);" +
        "const bf=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,bf);gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,3,-1,-1,3]),gl.STATIC_DRAW);" +
        "gl.enableVertexAttribArray(0);gl.vertexAttribPointer(0,2,gl.FLOAT,false,0,0);" +
        "const uR=gl.getUniformLocation(pr,'uR'),uT=gl.getUniformLocation(pr,'uT'),uE=gl.getUniformLocation(pr,'uE'),uC=gl.getUniformLocation(pr,'uC'),uW=gl.getUniformLocation(pr,'uW'),uWA=gl.getUniformLocation(pr,'uWA');" +
        "const rz=()=>{cv.width=innerWidth;cv.height=innerHeight;gl.viewport(0,0,cv.width,cv.height);};addEventListener('resize',rz);rz();" +
        "function frame(now){" +
        "  const dt=Math.min(0.08,(now-lastNow)*0.001);lastNow=now;" +
        "  stir*=Math.exp(-dt*1.55);if(stir<0.001)stir=0;" +
        "  wx+=(tx-wx)*Math.min(1,dt*6.5);wy+=(ty-wy)*Math.min(1,dt*6.5);" +
        "  gl.uniform2f(uR,cv.width,cv.height);gl.uniform1f(uT,(now-t0)*0.001*spd);gl.uniform1f(uE,elev);gl.uniform3fv(uC,col);gl.uniform2f(uW,wx,wy);gl.uniform1f(uWA,stir);" +
        "  gl.drawArrays(gl.TRIANGLES,0,3);requestAnimationFrame(frame);" +
        "}" +
        "requestAnimationFrame(frame);</script></body></html>";

    private static string BuildStudioClockHtml() =>
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\">" +
        "<style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0D1117}</style></head>" +
        "<body><canvas id=\"c\"></canvas><script>" +
        "const c=document.getElementById('c'),x=c.getContext('2d');" +
        "let accent='#FF5A36',scl=0.55;" +
        "const rz=()=>{c.width=innerWidth;c.height=innerHeight;};addEventListener('resize',rz);rz();" +
        "window.auraPropertyListener=(k,v)=>{if(k==='accentColor')accent=v;else if(k==='detailScale')scl=Math.max(0.25,parseFloat(v)/100);};" +
        "function draw(){" +
        "  x.fillStyle='#0D1117';x.fillRect(0,0,c.width,c.height);" +
        "  const cx=c.width*.5,cy=c.height*.5,r=Math.min(c.width,c.height)*(.18+scl*.18);" +
        "  x.beginPath();x.arc(cx,cy,r+14,0,Math.PI*2);x.fillStyle='#141A24';x.fill();" +
        "  x.lineWidth=1.5;x.strokeStyle='#283344';x.stroke();" +
        "  for(let i=0;i<60;i++){" +
        "    const a=(i*6-90)*Math.PI/180,maj=i%5===0;" +
        "    x.beginPath();x.moveTo(cx+Math.cos(a)*(r-(maj?14:6)),cy+Math.sin(a)*(r-(maj?14:6)));" +
        "    x.lineTo(cx+Math.cos(a)*r,cy+Math.sin(a)*r);" +
        "    x.strokeStyle=maj?'#B0BAC9':'#374458';x.lineWidth=maj?2.2:1;x.stroke();" +
        "  }" +
        "  const d=new Date(),sec=d.getSeconds()+d.getMilliseconds()/1000,min=d.getMinutes()+sec/60,hr=(d.getHours()%12)+min/60;" +
        "  const hand=(ang,len,w,col)=>{" +
        "    x.beginPath();x.moveTo(cx-Math.cos(ang)*16,cy-Math.sin(ang)*16);" +
        "    x.lineTo(cx+Math.cos(ang)*len,cy+Math.sin(ang)*len);" +
        "    x.strokeStyle=col;x.lineWidth=w;x.lineCap='round';x.stroke();" +
        "  };" +
        "  hand((hr*30-90)*Math.PI/180,r*.54,4.5,'#F3F1EA');" +
        "  hand((min*6-90)*Math.PI/180,r*.78,3.2,'#F3F1EA');" +
        "  hand((sec*6-90)*Math.PI/180,r*.86,1.8,accent);" +
        "  x.beginPath();x.arc(cx,cy,5.5,0,Math.PI*2);x.fillStyle=accent;x.fill();" +
        "  requestAnimationFrame(draw);" +
        "}" +
        "requestAnimationFrame(draw);</script></body></html>";

    private static string BuildDotMatrixHtml() =>
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\">" +
        "<style>html,body,canvas{margin:0;width:100%;height:100%;overflow:hidden;background:#0B0E13}</style></head>" +
        "<body><canvas id=\"c\"></canvas><script>" +
        "const c=document.getElementById('c'),x=c.getContext('2d');" +
        "let accent='#3898FF',spd=0.45,dens=0.55,t=0,lastNow=performance.now();" +
        "const trail=[];let prevX=-1,prevY=-1,wasAct=false;" +
        "const rz=()=>{c.width=innerWidth;c.height=innerHeight;};addEventListener('resize',rz);rz();" +
        "window.auraPropertyListener=(k,v)=>{if(k==='accentColor')accent=v;else if(k==='motionSpeed')spd=Math.max(0.1,parseFloat(v)/100);else if(k==='detailScale')dens=Math.max(0.2,parseFloat(v)/100);};" +
        "window.auraCursorListener=(px,py,nx,ny,act)=>{" +
        "  if(!act){wasAct=false;return;}" +
        "  if(wasAct){" +
        "    const move=Math.hypot(px-prevX,py-prevY);" +
        "    if(move>3){" +
        "      const e=Math.min(1,0.35+move*0.025);" +
        "      trail.push({x:px,y:py,e});" +
        "      if(trail.length>14)trail.shift();" +
        "      prevX=px;prevY=py;" +
        "    }" +
        "  }else{prevX=px;prevY=py;wasAct=true;}" +
        "};" +
        "function draw(now){" +
        "  const dt=Math.min(0.08,(now-lastNow)*0.001);lastNow=now;" +
        "  t+=dt*1.5*spd;x.fillStyle='#0B0E13';x.fillRect(0,0,c.width,c.height);" +
        "  const decay=Math.exp(-dt*3.4);" +
        "  for(let i=trail.length-1;i>=0;i--){trail[i].e*=decay;if(trail[i].e<0.03)trail.splice(i,1);}" +
        "  const step=Math.round(46-dens*22),cx=c.width*.5,cy=c.height*.5,invR2=1/(step*step*7.5);" +
        "  for(let py=step;py<c.height;py+=step){" +
        "    for(let px=step;px<c.width;px+=step){" +
        "      const dist=Math.hypot(px-cx,py-cy)*0.012;" +
        "      const w=(Math.sin(dist-t)+Math.cos((px-py)*0.006+t*.7))*.5;" +
        "      let boost=0;" +
        "      for(let k=0;k<trail.length;k++){" +
        "        const dx=px-trail[k].x,dy=py-trail[k].y;" +
        "        const b=trail[k].e*Math.exp(-(dx*dx+dy*dy)*invR2);" +
        "        if(b>boost)boost=b;" +
        "      }" +
        "      const act=Math.min(1,Math.max(0,w)+boost*0.75);" +
        "      x.beginPath();x.arc(px,py,1.3+act*2.6+boost*1.1,0,Math.PI*2);" +
        "      x.fillStyle=(act>0.42||boost>0.22)?accent:'rgba(140,155,176,'+(0.12+act*0.35)+')';" +
        "      x.fill();" +
        "    }" +
        "  }" +
        "  requestAnimationFrame(draw);" +
        "}" +
        "requestAnimationFrame(draw);</script></body></html>";
}
