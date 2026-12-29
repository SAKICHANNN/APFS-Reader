using Apfs.Reader;

namespace Apfs.Tests;
internal static partial class Suite
{
    public static void LocalCopyTests()
    {
        int before=count;
        const long minimum=(166L<<20)+21*4096;
        const long capacity=32L<<30;
        var empty=LocalDrives.EstimateCopy([]);
        Require(empty==new LocalCopyEstimate(0,LocalCopyLimit.None,0,0,minimum),"empty estimate");
        var one=LocalDrives.EstimateCopy([("My file.mov",65536)]);
        Require(one==new LocalCopyEstimate(1,LocalCopyLimit.None,65536,69632,minimum),"first two commits");
        Require(one.HasRoom(LocalDrives.EstimateSpace(minimum)) &&
            !one.HasRoom(LocalDrives.EstimateSpace(minimum-1)),"inclusive minimum host space");
        var exact=LocalDrives.EstimateCopy([("Film.mp4",capacity-4096)]);
        Require(exact.DriveBytes==capacity && exact.MinimumHostBytes==(34L<<30)+(166L<<20)+3*4096,
            "independent full payload, framing, starter, reserve and file creation");
        Require(exact.HasRoom(LocalDrives.EstimateSpace(exact.MinimumHostBytes)) &&
            !exact.HasRoom(LocalDrives.EstimateSpace(exact.MinimumHostBytes-1)) &&
            !exact.HasRoom(new(long.MaxValue,capacity-1)),"host and drive figures are separate");
        var many=LocalDrives.EstimateCopy([("Film.mp4",capacity-8192),("Empty",0)]);
        Require(many.FitsDrive && many.DriveBytes==capacity,"all names cost an allocation unit");
        foreach(long length in new[]{capacity-4095,capacity,capacity+1,long.MaxValue})
            Require(LocalDrives.EstimateCopy([("film",length)]).Limit==LocalCopyLimit.Capacity,"never round above limit");
        Require(LocalDrives.EstimateCopy([("a",capacity-8191),("b",0)]).Limit==LocalCopyLimit.Capacity,
            "one byte beyond a two-file drive");
        Reject<ArgumentOutOfRangeException>(()=>LocalDrives.EstimateCopy([("bad",-1)]),"negative length");
        foreach(string invalid in new[]{"","bad/one","NUL.txt","trailing.","trailing ","x\u0000y",
            "a\u0301","\ud800","x\uFDD0",new string('a',241)})
            Require(LocalDrives.EstimateCopy([(invalid,0)]).Limit==LocalCopyLimit.Name,"unsupported name");
        Require(LocalDrives.EstimateCopy([("Café.HEIC",42),("CAFÉ.heic",53)]).Limit==LocalCopyLimit.Duplicate,
            "same directory collision");
        Require(LocalDrives.EstimateCopy([(new string('图',240),42),("📷.heic",53)]).FitsDrive,
            "long UTF-8 and supplementary names");
        Require(LocalDrives.EstimateCopy([(new string('a',120),0)]).FixedImageMiB==4,
            "exact fixed name component");
        var longName=LocalDrives.EstimateCopy([(new string('a',121),0)]);
        Require(longName is {FitsDrive:true,NeedsGrowingNames:true,FixedImageMiB:null},"longer standalone name");
        var siblings=LocalDrives.EstimateCopy([("13976149490633136",1),("30014987371679333",2)]);
        Require(siblings is {FitsDrive:true,NeedsGrowingNames:true,FixedImageMiB:null},
            "existing fixed catalog pair does not block a growing drive");
        foreach(int mib in NativeVolumes.SizesMiB)
        {
            var length=NativeVolumes.MaxFileBytes(mib);
            foreach(long delta in new[]{0L,1L})
            {
                var selected=LocalDrives.EstimateCopy([("video",length+delta)]);
                Require(selected.FixedImageMiB==NativeVolumes.MinimumImageMiB([length+delta]),
                    "agreement on each side of a fixed capacity");
            }
        }
        var files=Enumerable.Range(0,32769).Select(i=>("pic"+i,4097L)).ToArray();
        var limit=LocalDrives.EstimateCopy(files);
        Require(limit.Limit==LocalCopyLimit.Items && !limit.HasRoom(new(long.MaxValue,capacity)),
            "refuse even when the host has room");
        var full=LocalDrives.EstimateCopy(files.AsSpan(0,32768));
        Require(full.FitsDrive && full.DriveBytes==32768L*12288 &&
            full.FileBytes==32768L*4097 && full.MinimumHostBytes==(166L<<20)+8192+32768L*16384,
            "rounded tails, per-name pages and journal envelopes for 32768 items");
        var random=new Random(931);
        for(int round=0;round<320;round++)
        {
            var selection=Enumerable.Range(0,random.Next(1,43)).Select(i=>
                ("Selection "+i,random.NextInt64(0,2L<<30))).ToArray();
            long used=0,data=0,pc=(166L<<20)+8192;
            foreach(var (_,size) in selection)
            {
                data+=size;
                used+=4096+((size+4095)/4096)*4096;
                long tail=size%65536;
                long records=17*(size/65536)+(tail==0?0:(tail+36+4071)/4072);
                pc+=8192+4096*records;
            }
            var result=LocalDrives.EstimateCopy(selection);
            Require(used>capacity?result.Limit==LocalCopyLimit.Capacity:
                result==new LocalCopyEstimate(selection.Length,LocalCopyLimit.None,data,used,Math.Max(pc,minimum)),
                "varied dense files compared with independent page accounting");
        }
        Console.WriteLine($"PASS  {count-before} local file selection estimates");
    }
}
