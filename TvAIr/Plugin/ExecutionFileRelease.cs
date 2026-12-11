using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TvAIr.Schedule;
using TvAIrPlugin;

namespace TvAIr.Plugin;

internal sealed partial class PluginCapabilityContext
{
    private sealed partial class IncomingExecutionApi
    {
        public TvAirExecutionReleaseReceipt ReleaseFiles(TvAirExecutionManifest manifest)
        {
            Require(PluginPermission.ManageReservations);TvAirExecutionManifestContract.Validate(manifest);
            return store.WithExecutionReleaseLock(()=>{
                var members=FileScope(manifest.Permit,manifest.DatabaseEpoch).Members;
                var plan=store.ReadExecutionRelease(owner,manifest);
                if(plan is null){
                    var current=ReadManifest(manifest.Permit,manifest.DatabaseEpoch);
                    if(!current.Ready||current.Manifest?.ManifestId!=manifest.ManifestId)throw new InvalidOperationException("execution_release_manifest_changed_or_pending");
                    var targets=manifest.Files.Select(f=>{
                        var row=files.FindReleasedById(f.FileId)??throw new IOException("Release file missing from catalog.");
                        if(Describe(row,manifest.Permit,members)!=f)throw new IOException("Release file changed.");
                        var path=Path.GetFullPath(row.FilePath);
                        using var identityHandle=OpenReleaseFile(path,0x80,1,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
                        if(identityHandle.IsInvalid)throw new IOException("Cannot capture release file identity.",new Win32Exception(Marshal.GetLastWin32Error()));
                        return new ExecutionReleaseFile(f,path,ReadReleaseIdentity(identityHandle));
                    }).ToArray();
                    if(targets.Select(f=>f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=targets.Length)throw new IOException("Release paths overlap.");
                    plan=new(manifest,targets);store.SaveExecutionRelease(owner,plan,null);
                }
                if(!plan.Completed&&!files.AreExclusiveExecutionPaths(plan.Files.Where(f=>!f.Deleted).Select(f=>f.Path).ToArray(),members.Keys.ToArray()))
                    throw new IOException("Release path has another catalog owner.");
                for(int i=0;i<plan.Files.Count;i++){
                    var target=plan.Files[i];if(target.Deleted)continue;
                    ReleaseClosedFile(target,manifest.Permit,members);
                    var next=plan.Files.ToArray();next[i]=target with{Deleted=true};var previous=plan;plan=plan with{Files=next};store.SaveExecutionRelease(owner,plan,previous);
                }
                return new TvAirExecutionReleaseReceipt(manifest.ManifestId,plan.Completed);
            });
        }
        private void ReleaseClosedFile(ExecutionReleaseFile target,TvAirExecutionStartPermit permit,IReadOnlyDictionary<int,int> members)
        {
            using var handle=OpenReleaseFile(target.Path,0x80010000,1,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
            if(handle.IsInvalid){
                int error=Marshal.GetLastWin32Error();
                if(error==2)return; // A persisted release plan makes delete-before-checkpoint replay safe.
                throw new IOException("Cannot exclusively open release file.",new Win32Exception(error));
            }
            var info=new FileInfo(target.Path);
            if((info.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Release file is a reparse point.");
            if(ReadReleaseIdentity(handle)!=target.Identity)throw new IOException("Release file identity changed.");
            var row=files.FindReleasedById(target.File.FileId)??throw new IOException("Release catalog entry disappeared.");
            if(!string.Equals(Path.GetFullPath(row.FilePath),target.Path,StringComparison.OrdinalIgnoreCase)||Describe(row,permit,members)!=target.File)
                throw new IOException("Release file changed after transfer.");
            byte delete=1;
            if(!MarkReleaseFile(handle,4,ref delete,1))throw new IOException("Cannot release closed file.",new Win32Exception(Marshal.GetLastWin32Error()));
        }
        [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]
        private static extern SafeFileHandle OpenReleaseFile(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
        [DllImport("kernel32.dll",EntryPoint="SetFileInformationByHandle",SetLastError=true)]
        [return:MarshalAs(UnmanagedType.Bool)]
        private static extern bool MarkReleaseFile(SafeFileHandle handle,int informationClass,ref byte information,uint size);
        [StructLayout(LayoutKind.Sequential)]
        private struct ReleaseIdentity { public ulong Volume;public ulong Low;public ulong High; }
        [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
        [return:MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetReleaseIdentity(SafeFileHandle handle,int informationClass,out ReleaseIdentity information,uint size);
        private static string ReadReleaseIdentity(SafeFileHandle handle)
        {
            if(!GetReleaseIdentity(handle,18,out var id,24))throw new IOException("Cannot verify release file identity.",new Win32Exception(Marshal.GetLastWin32Error()));
            return id.Volume.ToString("X16")+id.Low.ToString("X16")+id.High.ToString("X16");
        }
    }
}
