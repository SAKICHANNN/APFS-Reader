using Apfs.Core;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace Apfs.Reader;

internal sealed partial class WorkspaceFileGuard
{
    // WinFsp owns creation and delete-on-close of one new child. We own
    // only parent handles. Never remove, reuse or repair an existing name.
    internal sealed class FolderLocation:IMountFolder
    {
        readonly List<SafeFileHandle> held=[];
        readonly string parent,finalParent;
        readonly FileKey key;
        readonly object gate=new();
        public string MountPoint {get;}

        internal static FolderLocation ForUser()=>new(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,Environment.SpecialFolderOption.DoNotVerify),Guid.NewGuid());

        internal static string Candidate(string parent,Guid id)
        {
            if(id==Guid.Empty || string.IsNullOrWhiteSpace(parent) || parent.Length<=3 ||
                parent.EndsWith('\\') || parent.EndsWith('/'))
                throw new IOException("Choose an existing local folder.");
            string path=Path.Combine(parent,"APFS Reader "+id.ToString("N"));
            // WinFsp takes an ordinary absolute directory path. Leave room
            // for the trailing separator and reject extended or remote paths.
            if(path.Length>240)throw new IOException("The local mount path is too long.");
            _=Components(path,"");
            return path;
        }

        internal FolderLocation(string parent,Guid id)
        {
            this.parent=parent;
            MountPoint=Candidate(parent,id);
            try
            {
                (finalParent,ulong volume)=PinParents(MountPoint,Components(MountPoint,""),held);
                key=Confirm(held[^1],finalParent,true,volume).Key;
                var fs=new StringBuilder(64);
                if(!GetVolumeInformationByHandleW(held[^1],0,0,out _,out _,out uint flags,fs,64) ||
                    fs.ToString()!="NTFS" || (flags&0x80080)!=0x80)
                    throw new IOException("A temporary folder needs writable local NTFS with mount point support.");
                using var access=Relative(held[^1],"",Mode.MountParent);
                if(WindowsInput.Stamp(access,true).Key!=key)
                    throw new IOException("The local mount folder changed.");
                RequireVacant();
            }
            catch{Dispose();throw;}
        }

        public void CheckParent()
        {
            lock(gate)
            {
                ObjectDisposedException.ThrowIf(held.Count==0,this);
                CheckImageParent(held[^1]);
                using var current=WindowsInput.Open(parent,true,exact:true)!;
                if(Confirm(current,finalParent,true,key.Volume).Key!=key ||
                    Confirm(held[^1],finalParent,true,key.Volume).Key!=key)
                    throw new IOException("The temporary folder is no longer on the same volume.");
            }
        }

        public void RequireVacant()
        {
            lock(gate)
            {
                CheckParent();
                if(WindowsInput.RequireLocal(MountPoint,true,true,allowAbsent:true))
                    throw new IOException("The temporary mount name is already in use.");
            }
        }

        public void Dispose()
        {
            lock(gate)
            {
                for(int i=held.Count-1;i>=0;i--)held[i].Dispose();
                held.Clear();
            }
        }
    }
}
