// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Nota.Mcp.Tools;

public sealed partial class ExportTools
{
    public sealed record StereoBand(double? Rms, double? Lr, double? Position, double? Mono, double? SideMid,
        double? Width, double? Correlation, bool Silent);
    public sealed record StereoRow(int TrackId, string Track, string Section, Dictionary<string,StereoBand> Bands);

    [McpServerTool(Name = "analyze_stereo_scene"), ToolSafety(Safety.Read), Description(
        "Master + 1..15 tracks. Band LR in dB positive left, position -1..1, width = side power fraction. Stopped only.")]
    public async Task<StereoRow[]> AnalyzeStereoScene(int[] trackIds,double startBeat,double lengthBeats,double preRollBeats=2)
    {
        if (trackIds.Length is < 1 or > 15 || trackIds.Distinct().Count()!=trackIds.Length)
            throw new ArgumentException("Supply 1..15 unique track IDs.");
        var names = await Read(() => trackIds.ToDictionary(i=>i,
            i=>tracks.FindById(i)?.Name ?? throw new ArgumentException("Missing track.")));
        var dir = Path.Combine(Path.GetTempPath(),"nota-scene-"+Guid.NewGuid().ToString("N"));
        try
        {
            var render=await ListenMultitrack(startBeat,lengthBeats,trackIds.Select(i=>new AudioTapTools.Tap(i)).ToArray(),dir,preRollBeats)
                .ConfigureAwait(false);
            return render.Files.Select(file =>
            {
                var bytes=File.ReadAllBytes(file.Path);
                var bands=AnalyzeStereo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(bytes.AsSpan(44)),render.SampleRate);
                return new StereoRow(file.TrackId,names.GetValueOrDefault(file.TrackId,"Master"),
                    FormattableString.Invariant($"{startBeat:0.##} – {startBeat+lengthBeats:0.##}"),bands);
            }).ToArray();
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                foreach (string path in Directory.EnumerateFiles(dir,"*.wav")) File.Delete(path);
                Directory.Delete(dir);
            }
        }
    }

    // One control-thread pass. Adjacent two-pole low passes split the energy into broad listening bands.
    internal static Dictionary<string,StereoBand> AnalyzeStereo(ReadOnlySpan<float> samples,int sr)
    {
        int[] cuts = [20,120,460,2300,5300,Math.Min(16000,(int)(sr*.49))];
        var bands = new Dictionary<string,StereoBand>();
        var energies = new Power[cuts.Length];
        var lp = cuts.Select(hz => new Split(hz,sr)).ToArray();
        for (int i=0;i<samples.Length;i+=2)
        {
            float l=samples[i], r=samples[i+1];
            if (!float.IsFinite(l) || !float.IsFinite(r)) throw new InvalidDataException("Non-finite audio.");
            energies[0].Add(l,r);
            double prevL=0,prevR=0;
            for (int k=0;k<lp.Length;k++)
            {
                var (a,b)=lp[k].Next(l,r);
                if (k>0) energies[k].Add(a-prevL,b-prevR);
                prevL=a;
                prevR=b;
            }
        }
        for (int i=0;i<energies.Length;i++)
            bands[i==0?"Σ":$"{cuts[i-1]}–{cuts[i]}"]=energies[i].Measure(samples.Length/2);
        return bands;
    }

    private struct Power
    {
        private double ll, rr, lr;
        public void Add(double l,double r) { ll+=l*l; rr+=r*r; lr+=l*r; }
        private static double? Db(double value) => value>0 && double.IsFinite(value) ? Math.Round(10*Math.Log10(value),3) : null;
        public readonly StereoBand Measure(int n)
        {
            double e=ll+rr, mid=Math.Max(0,(e+2*lr)/2), side=Math.Max(0,(e-2*lr)/2);
            return new(Db(e/(2*n)),Db(ll/rr),e>0?(rr-ll)/e:null,Db(mid/e),Db(side/mid),
                e>0?side/e:null, ll*rr>0 ? Math.Clamp(lr/Math.Sqrt(ll*rr),-1,1) : null, e < 2e-12*n);
        }
    }

    private sealed class Split(int hz,int sr)
    {
        private readonly double _k=1-Math.Exp(-2*Math.PI*hz/sr);
        private double _l,_r,_ll,_rr;
        public (double,double) Next(double l,double r)
        {
            _l+=_k*(l-_l); _r+=_k*(r-_r);
            _ll+=_k*(_l-_ll); _rr+=_k*(_r-_rr);
            return (_ll,_rr);
        }
    }
}
