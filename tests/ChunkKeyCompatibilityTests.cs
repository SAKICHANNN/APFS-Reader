using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using System.Text;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ChunkKeyCompatibilityTests()
    {
        int before=count;
        foreach(int mib in new[]{192,512,1024,4096,16384})
            ChunkVolumeCases.StableReceipt(mib);
        Console.WriteLine($"PASS  {count-before} multi-chunk receipt compatibility checks");
    }

    static partial class ChunkVolumeCases
    {
        // Stable input for the history serializer only. Full-volume tests
        // independently compute the publication SHA from every image byte.
        internal static void StableReceipt(int mib)
        {
            string digest=Convert.ToHexString(SHA256.HashData("APFS Reader receipt fixture"u8));
            var plan=Create(mib);
            try
            {
                for(int n=2;n<=10;n++)
                {
                    var next=Next(plan,n);
                    plan.Dispose();
                    plan=next;
                    if(n is not (8 or 10)) continue;
                    var key=plan.HistoryKey(digest);
                    Require(ChunkVolume.MatchesHistoryKey(key,n,plan.View.Length,digest) &&
                        NativeVolumes.HistoryMatches(key,n,plan.View.Length,digest),
                        "old receipt format and public admission");
                    var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(key)));
                    // Generated with the 0.33.0 serializer.
                    string expected=(mib,n) switch
                    {
                        (192,8)=>"BF85D39BBCE74EEB2E5933AA22E5AA16D1679A2E80F2B62179E7BA9551282894",
                        (192,10)=>"64D481445EF94D79B17A9690D2F619077D170D708934107F7D406960B51DA132",
                        (512,8)=>"158BD815D5F20EC18127E8C8BB9226BCA43E674CA4B465BCD17F6C115B37A9E7",
                        (512,10)=>"7D690FCAF6110877A7BE0256B58629D76698455E4ED2110A76C5C39B7D8448D3",
                        (1024,8)=>"8D0427EC9CC8A46BAF4A6EC1EE19D997C35D1432630F20F978EB6521148F9DFD",
                        (1024,10)=>"D3CC231B8E98340F3ECC1769E25F06697A9A2E6D9E8538A11E5DDA600933FE00",
                        (4096,8)=>"6BF64FA8E67ED0227C5B7447946F8A156528A9FED0B5277DAA3788BDBACE70DA",
                        (4096,10)=>"E966CE35F8B6BD72851EEAFDEC52105BA5786CFE62B5A756AB807C77C0B0722B",
                        (16384,8)=>"B3898BD9FB0AE239B919729FE0ABDA63CC0D2559BB111B360CDB56ED5F1F7A6B",
                        (16384,10)=>"ABB6C1E6BF4FC79F762F932496EBAE8603B1E330B93523E6DEE71B427DEA553B",
                        _=>throw new InvalidOperationException()
                    };
                    Require(fingerprint==expected,$"receipt bytes changed for {mib} MiB, XID {n}");
                }
            }
            finally{plan.Dispose();}
        }
    }
}
