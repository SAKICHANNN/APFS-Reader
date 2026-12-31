using Apfs.Tests;
if(args is ["interop-wide-stream" or "interop-local-stream" or "interop-import-stream" or "interop-patch-stream"])
{
    try{Suite.WideInteropStream(args[0]);return 0;}
    catch(Exception ex) when(ex is InvalidDataException or IOException or InvalidOperationException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}
if(args is ["folder-view-lab","--synthetic-only"])
{
    try{Suite.FolderViewLab();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-windows","--synthetic-only","--private-directory"])
{
    try{Suite.ExistingWindows();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["directory-drive"]){Suite.DirectoryDriveTests();return 0;}
if(args is ["new-drive-space"]){Suite.NewDriveSpaceTests();return 0;}
if(args is ["recovery-scan"]){Suite.DeviceRecoveryMemoryTests();return 0;}
if(args is ["workspace-read-windows"]){Suite.WorkspaceReadWindows("artifacts");return 0;}
if(args is ["workspace-read-meter"]){Suite.WorkspaceReadWindows("artifacts",true);return 0;}
if(args is ["workspace-repack"]){Suite.WorkspaceRepackTests("artifacts");return 0;}
if(args is ["workspace-versions"]){Suite.WorkspaceVersionTests("artifacts");return 0;}
if(args is ["workspace-history"]){Suite.WorkspaceHistoryTests("artifacts");return 0;}
if(args is ["mount-labels"]){Suite.MountLabelTests();return 0;}
if(args is ["volume-choice"]){await Suite.VolumeChoiceTests();return 0;}
if(args is ["gpt-sparse-stage"]){Suite.GptSparseStageTests();return 0;}
if(args is ["gpt-stage"]){Suite.GptStageChecks();return 0;}
if(args is ["workspace-query"]){Suite.WorkspacePublicationTests("artifacts");return 0;}
if(args is ["live-query"]){Suite.LiveQueryTests("artifacts");return 0;}
if(args is ["journal-io"]){Suite.JournalIo();return 0;}
if(args is ["driver-lab"]){DriverLabLocation.Check();return 0;}
if(args is ["startup-fixture",var outcome])return await Suite.StartupFixtureWorker(outcome);
if(args is ["drive-startup"]){await Suite.DriveStartupTests();await Suite.DriveStartupProcesses();return 0;}
if(args is ["workspace-range"]){Suite.WorkspaceRangeReadTests();return 0;}
if(args is ["fragment-read"]){Suite.FragmentChecks();return 0;}
if(args is ["fragment-meter"]){Suite.FragmentMeter();return 0;}
if(args is ["capture-device"]){await Suite.CaptureDeviceChecks();return 0;}
if(args is ["device-service"]){await Suite.DeviceServiceTests();return 0;}
if(args is ["device-recovery"]){Suite.DeviceRecoveryMemoryTests();Suite.DeviceRecoveryTests();return 0;}
if(args is ["indexed-drive"]){await Suite.IndexedDriveTests();return 0;}
if(args is ["device-journal"]){await Suite.DeviceJournalTests();return 0;}
if(args is ["receipt-folder"])
{
    Suite.ReceiptFolderChecks();
    Suite.ImageCheckFileTests();
    return 0;
}
if(args is ["device-workspace"]){await Suite.DeviceWorkspaceTests();return 0;}
if(args is ["indexed-session"]){await Suite.IndexedSessionTests();return 0;}
if(args is ["partition-index-ntfs"]){Suite.TestPartitionFileNtfs();return 0;}
if(args is ["destination-ntfs"]){Suite.DestinationNtfs();return 0;}
if(args is ["destination-root"]){Suite.DestinationRootBinding();return 0;}
if(args is ["partition-index-file"]){Suite.PartitionIndexFileTests();return 0;}
if(args is ["source-binding"]){Suite.PhysicalSourceBindingTests();return 0;}
if(args is ["workspace-destination"]){Suite.WorkspaceDestinationTests();return 0;}
if(args is ["capture-timing" or "capture-fixed",var delay])
{
    Suite.CaptureTiming(int.Parse(delay),args[0]=="capture-fixed");
    return 0;
}
if(args is ["capture-blocks"] or ["capture-large"]){Suite.CaptureTests(args[0]=="capture-large");return 0;}
if(args is ["verified-slice"]){Suite.VerifiedSliceTests("artifacts");return 0;}
if(args is ["chunk-stage-512"] or ["chunk-stage-1024"])
{
    Suite.ChunkActiveImageTests("artifacts",false,args[0]=="chunk-stage-512"?512:1024);
    return 0;
}
if(args is ["continuation"]){Suite.ContinuationTests();return 0;}
if(args is ["native-stream-edits"]){Suite.NativeStreamEdits();return 0;}
if(args is ["chunk-geometry"])
{
    Suite.LabChunkLayoutTests("artifacts");
    Suite.LabChunkAdmissionTests("artifacts");
    Suite.ReopenSlotTests();
    return 0;
}
if(args is ["chunk-key-compat"]){Suite.ChunkKeyCompatibilityTests();return 0;}
if(args is ["chunk-history-64"]){Suite.ChunkContinuationTests(false,review64:true);return 0;}
if(args is ["chunk-continuation-huge"]){Suite.ChunkContinuationTests(false,huge:true);return 0;}
if(args is ["image-reopen-check"])
{
    Suite.ImageReopenChecks();
    Suite.DriveReceiptTests("artifacts");
    return 0;
}
if(args is ["image-fit"]){Suite.ImageFitTests();return 0;}
if(args is ["sparse-output"]){Suite.SparseOutputTests();return 0;}
if(args is ["interop-images"]){Suite.InteroperabilityImages("artifacts");return 0;}
if(args is ["directory-profile"]){Suite.DirectoryProfile();return 0;}
if(args is ["directory-profile-long"]){Suite.DirectoryProfile(true);return 0;}
if(args is ["local-scale"]){Suite.LocalScaleTests("artifacts");return 0;}
if(args is ["local-wide"]){Suite.LocalWideTests("artifacts");return 0;}
if(args is ["folder-host"]){Suite.FolderHostTests("artifacts");return 0;}
if(args is ["folder-identity"]){Suite.FolderVolumeTests("artifacts");return 0;}
if(args is ["folder-location"]){Suite.FolderLocationTests("artifacts");return 0;}
if(args is ["local-intervals"]){Suite.LocalIntervals();return 0;}
if(args is ["local-append"]){Suite.LocalAppendProfile("artifacts");return 0;}
if(args is ["local-dense"]){Suite.LocalDense("artifacts");return 0;}
if(args is ["standalone-names"]){Suite.StandaloneNames();return 0;}
if(args is ["standalone-limits"]){Suite.LabFreshAdversarialTests("artifacts");return 0;}
if(args is ["standalone-catalog"])
{
    Suite.LabTreeTests("artifacts");
    Suite.LabFreshCatalogTests("artifacts");
    Suite.LabFreshWorkspaceTests("artifacts");
    Suite.WorkspaceAdmissionTests("artifacts");
    return 0;
}
if(args is ["local-checks"]){Suite.LocalDriveCheckTests("artifacts");return 0;}
if(args is ["local-copy-plan"]){Suite.LocalCopyTests();return 0;}
if(args is ["local-drive"]){Suite.LocalDriveTests("artifacts");return 0;}
if(args is ["native-image-only"]){Suite.NativeImageTests("artifacts");return 0;}
if(args is ["sparse-seed-64"]){Suite.SparseSeedTests(65536);return 0;}
if(args is ["sparse-seed-huge"]){Suite.SparseSeedTests(16384);return 0;}
if(args is ["sparse-seed"]){Suite.SparseSeedTests();return 0;}
if(args is ["chunk-continuation-wide"]){Suite.ChunkContinuationTests(false,true);return 0;}
if(args is ["chunk-continuation"] or ["chunk-continuation-large"]){Suite.ChunkContinuationTests(args[0]=="chunk-continuation-large");return 0;}
if(args is ["continuation-history"]){Suite.ContinuationHistoryTests();return 0;}
if(args is ["published-workspace"]){Suite.PublishedWorkspaceTests();return 0;}
if(args is ["active-chunk-continuation"]){Suite.ActiveChunkContinuationTests();return 0;}
if(args is ["active-continuation"]){Suite.ActiveContinuationTests();return 0;}
if(args is ["continuation-anchor"]){Suite.ContinuationAnchorTests();return 0;}
if(args is ["continuation-admission"]){Suite.ContinuationAdmissionTests();return 0;}
if(args is ["continuation-publish"]){Suite.ContinuationPublishTests();return 0;}
if(args is ["reopen-source"]){Suite.ReopenSourceTests("artifacts");return 0;}
if(args is ["gpt-chunk-stage"] or ["gpt-chunk-refusal"])
{
    Suite.ChunkActiveImageTests("artifacts",args[0]=="gpt-chunk-refusal",sector:4096);
    return 0;
}
if(args is ["gpt-chunk-512"] or ["gpt-chunk-1024"])
{
    Suite.ChunkActiveImageTests("artifacts",false,args[0]=="gpt-chunk-512"?512:1024,512);
    return 0;
}
if(args is ["chunk-stage"] or ["chunk-refusal"]){Suite.ChunkActiveImageTests("artifacts",args[0]=="chunk-refusal");return 0;}
if(args is ["chunk-export"]){Suite.LabChunkExport("artifacts");return 0;}
if(args is ["workspace-source"]){Suite.LabWorkspaceSourceTests("artifacts");return 0;}
if(args is ["workspace-native-wide"]){Suite.WideImportTests(native:true);return 0;}
if(args is ["workspace-import-wide"]){Suite.WideImportTests();return 0;}
if(args is ["workspace-import"]){Suite.LabWorkspaceImportTests("artifacts");return 0;}
if(args is ["checkpoint-exit","--synthetic-only"])return Suite.CheckpointExit();
if(args is ["existing-interop","sensitive" or "folded"] && Console.IsOutputRedirected)
{
    Suite.ExistingInterop(args[1]=="folded");
    return 0;
}
if(args is ["existing-large" or "existing-large-session","--synthetic-only","1024" or "4096" or "16384" or "65536"])
{
    try
    {
        Suite.LargeRevision(int.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture),
            args[0]=="existing-large-session");
        return 0;
    }
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-large-disk" or "existing-large-disk-session","--synthetic-only",
    "192" or "512" or "1024" or "4096" or "16384" or "65536","512" or "4096"])
{
    try
    {
        Suite.LargeRevision(int.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture),args[0]=="existing-large-disk-session",
            int.Parse(args[3],System.Globalization.CultureInfo.InvariantCulture));
        return 0;
    }
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-disk-request"]){try{Suite.ExistingDiskRequestTests();return 0;}catch(Exception ex){Console.Error.WriteLine(ex);return 1;}}
if(args is ["existing-disk-session"]){try{Suite.ExistingDiskSessionTests();return 0;}catch(Exception ex){Console.Error.WriteLine(ex);return 1;}}
if(args is ["existing-disk"]){try{Suite.ExistingDiskTests();return 0;}catch(Exception ex){Console.Error.WriteLine(ex);return 1;}}
if(args is ["existing-flat"]){Suite.ExistingFlat();return 0;}
if(args is ["existing-callbacks"]){Suite.ExistingCallbacks();return 0;}
if(args is ["existing-move"]){Suite.ExistingMoveTests();return 0;}
if(args is ["existing-create"]){Suite.ExistingCreateTests();return 0;}
if(args is ["existing-recorded-exit","--synthetic-only","Ready" or "Retired" or "PayloadSector" or
    "Payload" or "Objects" or "Space" or "Map" or "Checkpoint" or "PrimarySector" or "Clean"] &&
    Console.IsOutputRedirected)
{
    try{Suite.ExistingRecordedExit(args[2]);return 1;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-recorded-read","--synthetic-only"] && Console.IsInputRedirected && Console.IsOutputRedirected)
{
    try{Suite.ExistingRecordedRead();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-chain-exit","--synthetic-only","BeforeIntent" or "Ready" or "Retired" or "PayloadSector" or
    "Payload" or "Objects" or "Space" or "Map" or "Checkpoint" or "PrimarySector" or "Clean"] &&
    Console.IsOutputRedirected)
{
    try{Suite.ExistingChainExit(args[2]);return 1;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-chain-read" or "existing-chain-review","--synthetic-only"] &&
    Console.IsInputRedirected && Console.IsOutputRedirected)
{
    try{Suite.ExistingChainRead(args[0]=="existing-chain-review");return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-recorded-chain","--synthetic-only"])
{
    try{Suite.ExistingRecordedChain();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-recorded-session","--synthetic-only"])
{
    try{Suite.ExistingRecordedSession();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-recorded-file","--synthetic-only"])
{
    try{Suite.ExistingRecordedFiles();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-recorded-history"])
{
    try{Suite.ExistingRecordedHistory();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-recorded"])
{
    try{Suite.ExistingRecorded();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-change-record"])
{
    try{Suite.ExistingChangeRecord();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-cuts"]){Suite.ExistingCutTests();return 0;}
if(args is ["existing-publish"]){Suite.ExistingPublishTests();return 0;}
if(args is ["existing-stream"]){Suite.ExistingStreamTests();return 0;}
if(args is ["existing-space"]){Suite.ExistingSpaceTests();return 0;}
if(args is ["existing-exit","--synthetic-only","sensitive" or "folded"] && Console.IsOutputRedirected)
    return Suite.ExistingExit(args[2]=="folded");
if(args is ["existing-exit","--synthetic-only","sensitive" or "folded","pending" or "replacement"]
    && Console.IsOutputRedirected)
    return Suite.ExistingExit(args[2]=="folded",args[3]);
if(args is ["existing-disk-exit","--synthetic-only","sensitive" or "folded","512" or "4096",
    "linked" or "pending" or "replacement"] && Console.IsOutputRedirected)
    return Suite.ExistingExit(args[2]=="folded",args[4]=="linked"?null:args[4],args[3]=="512"?512:4096);
if(args is ["existing-pressure"]){Suite.ExistingPressureTests();return 0;}
if(args is ["existing-tags" or "existing-tag-hints"])
{
    try{Suite.ExistingTagTests(args[0]=="existing-tag-hints");return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-hints"]){Suite.ExistingHintTests();return 0;}
if(args is ["existing-admission"]){Suite.ExistingAdmissionTests();return 0;}
if(args is ["existing-request"]){Suite.ExistingRequestTests();return 0;}
if(args is ["existing-host"]){Suite.ExistingHostTests();return 0;}
if(args is ["existing-backing"]){Suite.ExistingBacking();return 0;}
if(args is ["existing-session"]){Suite.ExistingSessionTests();return 0;}
if(args is ["existing-payload" or "existing-cumulative","--synthetic-only"] or
    ["existing-payload" or "existing-cumulative","--synthetic-only","4096" or "16384"])
{
    try
    {
        Suite.ExistingPayload(args[0]=="existing-cumulative",
            args.Length==3?int.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture):1024);
        return 0;
    }
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-disk-tail","--synthetic-only","512" or "4096"])
{
    try{Suite.ExistingTail(int.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture));return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-hole-growth","--synthetic-only"] or ["existing-hole-growth","--synthetic-only","capacity"])
{
    try{Suite.ExistingHoleGrowth(args.Length==3);return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-hole-session","--synthetic-only"])
{
    try{Suite.ExistingHoleSession();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-ranges","--synthetic-only"])
{
    try{Suite.ExistingRanges();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-holes","--synthetic-only"])
{
    try{Suite.ExistingHoles();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-tail","--synthetic-only"])
{
    try{Suite.ExistingTail();return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-growth","--synthetic-only"]){Suite.ExistingGrowth();return 0;}
if(args is ["existing-sparse"]){Suite.ExistingSparseCopy();return 0;}
if(args is ["existing-stage"]){Suite.ExistingStageTests();return 0;}
if(args is ["existing-wide-audit"]){Suite.ExistingWideAudit();return 0;}
if(args is ["existing-audit"]){Suite.ExistingAuditTests();return 0;}
if(args is ["existing-target"]){Suite.ExistingTargetTests();return 0;}
if(args is ["existing-formatted","--synthetic-only","disk-vector","512" or "4096"])
{
    try{return Suite.ExistingVector(false,args[3]=="512"?512:4096);}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-formatted","--synthetic-only","vector" or "vector-exit"])
{
    try{return Suite.ExistingVector(args[2]=="vector-exit");}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-formatted","--synthetic-only","4" or "16"])
{
    try{Suite.ExistingFormatted(args[2]=="4"?4:16);return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}
if(args is ["existing-placement"]){Suite.ExistingPlacement();return 0;}
if(args is ["existing-chunks"]){Suite.ExistingChunkTests();return 0;}
if(args is ["existing-queue"]){Suite.ExistingQueueTests();return 0;}
if(args is ["existing-volume"]){Suite.ExistingVolumeTests();return 0;}
if(args is ["existing-names"]){Suite.ExistingNames();return 0;}
if(args is ["unicode9-vectors"]){Suite.Unicode9Vectors();return 0;}
if(args is ["unicode9-names"]){Suite.Unicode9Names();return 0;}
if(args is ["checkpoint-cuts"]){Suite.CheckpointCutTests();return 0;}
if(args is ["chunk-volume"]){Suite.LabChunkVolumeTests("artifacts");return 0;}
if(args is ["lab-crash-child"])return Suite.LabCrashChild();
if(args is ["lab-crash-process"]){Suite.LabCrashProcessTests("artifacts");return 0;}
if(args is ["image-revision"])
{
    Suite.FreshRevisionTests("artifacts");
    Suite.WorkspaceAdmissionTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="resource-index")
{
    Suite.ResourceIndexTests();
    Suite.ResourcePageTests();
    Suite.CompressionSizeTests("artifacts");
    Suite.ExternalForkTests("artifacts",true);
    Suite.ExternalForkPolicyTests("artifacts");
    Suite.ExternalForkReadTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0] is "paging" or "paging-mount")
{
    Suite.DirectoryPagingTests("artifacts",args[0]=="paging-mount");
    return 0;
}
if(args.Length==1 && args[0]=="space-budget-mount")
{
    Suite.SpaceBudgetMountTests();
    return 0;
}
if(args.Length==1 && args[0]=="space-budget-image")
{
    Console.WriteLine(Suite.SpaceBudgetImage());
    return 0;
}
if(args.Length==1 && args[0]=="access-transition")
{
    Suite.CancellableReadsTests();
    Suite.AccessTransitionTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="map-budget")
{
    Suite.MapBudgetTests();
    return 0;
}
if(args.Length==1 && args[0]=="coverage-scale")
{
    Suite.CoverageScaleTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="shell-view")
{
    await Suite.ShellViewChecks("artifacts");
    return 0;
}
if(args.Length==1 && args[0] is "segments" or "segments-mount")
{
    Suite.UdifSegmentCases("artifacts");
    Suite.UdifSegmentCodecTests();
    Suite.UdifSegmentLayoutChecks("artifacts");
    Suite.SegmentedSessionChecks("artifacts",args[0]=="segments-mount");
    return 0;
}
if(args.Length==1 && args[0] is "selection" or "selection-mount")
{
    Suite.DriveSelectionChecks("artifacts",args[0]=="selection-mount");
    return 0;
}
if(args.Length==1 && args[0]=="lookup")
{
    Suite.PathLookupChecks();
    return 0;
}
if(args.Length==1 && args[0] is "power" or "power-subscribe")
{
    if(args[0]=="power-subscribe")Suite.PowerSubscriptionChecks();
    await Suite.DevicePowerChecks();
    await Suite.DeviceExitChecks();
    await Suite.SessionPowerChecks();
    var cli=Path.GetFullPath(Path.Combine("src","Cli","bin","Release","net10.0-windows","apfs.dll"));
    var assembly=System.Reflection.Assembly.LoadFrom(cli);
    await Suite.HelperExitCliChecks(assembly);
    Suite.IndexDeviceCommandTests(assembly);
    return 0;
}
if(args.Length==1 && args[0]=="coverage")
{
    Suite.BatchCoverageTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="copy")
{
    Suite.TestCopy("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="local")
{
    Suite.LocalCheck("artifacts");
    return 0;
}
if(args.Length==1 && args[0] is "metadata" or "metadata-mount")
{
    Suite.MetadataChecks("artifacts",args[0]=="metadata-mount");
    return 0;
}
if(args.Length==1 && args[0]=="link-evidence")
{
    Suite.LinkEvidenceProbe("artifacts",true);
    return 0;
}
if(args.Length==1 && args[0]=="index")
{
    Suite.IndexChecks("artifacts");
    return 0;
}
if(args.Length==1 && args[0] is "sparse" or "sparse-mount")
{
    Suite.SparseChecks("artifacts",args[0]=="sparse-mount");
    return 0;
}
if(args.Length==1 && args[0]=="wide")
{
    await Suite.WideCheck("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="bridge")
{
    await Suite.TestBridge("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="discovery-report")
{
    Suite.DiscoveryReportTests();
    return 0;
}
if(args.Length==1 && args[0]=="discovery")
{
    foreach(var disk in Apfs.Device.Discovery.Scan())
    {
        disk.Validate();
        Console.WriteLine($"{disk} {disk.Bus} {disk.Sector} {disk.DiskSize} {disk.Offset} {disk.Size}");
        Apfs.Device.Discovery.Recheck(disk,default);
    }
    return 0;
}
if(args.Length==1 && args[0] is "compression" or "compression-mount")
{
    Suite.MacCompression("artifacts",args[0]=="compression-mount");
    Suite.ExternalForkDeliveryTests("artifacts",args[0]=="compression-mount");
    if(args[0]=="compression-mount")Suite.ExternalForkCallbackTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="finder-tags")
{
    Suite.TestFinderTags("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="binary-plist")
{
    Suite.TestBinaryPlist("artifacts");
    return 0;
}
if(args.Length==1 && args[0] is "udif" or "udif-mount")
{
    Suite.UdifCases("artifacts",args[0]=="udif-mount");
    return 0;
}
if(args.Length==1 && args[0]=="explorer")
{
    Suite.ExplorerCases("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="pairs")
{
    Suite.PairMountCheck("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="shell-outcomes")
{
    await Suite.ShellCopyOutcomes("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="shell")
{
    await Suite.ShellCopyCheck("artifacts");
    return 0;
}
if(args is ["workspace-close"]){Suite.WorkspaceCloseTests("artifacts");return 0;}
if(args.Length==1 && args[0]=="fresh-image")
{
    Suite.LabFreshImageTests("artifacts");
    Suite.ImageGeometryTests("artifacts");
    Suite.LabCycleTests("artifacts");
    Suite.LabCycleRollingTests("artifacts");
    Suite.LabCycleRecycleTests("artifacts");
    Suite.LabCycleOriginTests("artifacts");
    Suite.LabCycleRecoveryTests("artifacts");
    Suite.LabCyclePlanTests("artifacts");
    Suite.LabCycleFileTests("artifacts");
    Suite.LabCycleIdentityTests("artifacts");
    Suite.LabWorkspaceCycleTests("artifacts");
    Suite.LabFreshWorkspaceTests("artifacts");
    Suite.FreshImageFileTests("artifacts");
    Suite.WorkspaceReceiptTests("artifacts");
    Suite.WorkspaceFingerprintTests("artifacts");
    Suite.DriveReceiptTests("artifacts");
    Suite.DriveSaveTests("artifacts");
    Suite.NativeImageTests("artifacts");
    Suite.LabFreshAdversarialTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="workspace-callbacks")
{
    Suite.WorkspaceCallbackTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="drive-save")
{
    Suite.DriveSaveTests("artifacts");
    return 0;
}
if(args is ["workspace-recovery"]){Suite.WorkspaceRecoveryTests("artifacts");return 0;}
if(args is ["native-opening-file"]){await Suite.NativeOpeningFile();return 0;}
if(args is ["native-opening"]){await Suite.NativeOpeningTests("artifacts");return 0;}
if(args is ["native-cli-options"]){Suite.NativeCommandOptions();return 0;}
if(args is ["native-plan"])
{
    Suite.NativeVolumeTests("artifacts");
    Suite.DriveInventoryTests("artifacts");
    Suite.NativePreparationTests();
    return 0;
}
if(args is ["native-disk"]){Suite.NativeDiskTests();return 0;}
if(args is ["gpt-wide-16"]){Suite.GptWideTests(16384);return 0;}
if(args is ["gpt-wide-64"]){Suite.GptWideTests(65536);return 0;}
if(args is ["gpt-wide"]){Suite.GptWideTests();return 0;}
if(args is ["gpt-reopen"]){Suite.GptReopenChecks();return 0;}
if(args is ["active-image"])
{
    Suite.NativeVolumeTests("artifacts");
    Suite.DriveInventoryTests("artifacts");
    Suite.ActiveImageTests("artifacts");
    return 0;
}
if(args is ["live-volumes"]){Suite.LabVolumeLayoutTests("artifacts");return 0;}
if(args is ["large-profiles"])
{
    Suite.FreshReadRangeTests("artifacts");
    Suite.LabChunkLayoutTests("artifacts");
    Suite.ReopenSlotTests();
    Suite.LabChunkSpaceTests("artifacts");
    Suite.LabChunkRingTests("artifacts");
    Suite.LabChunkCatalogTests("artifacts");
    Suite.LabChunkWorkspaceTests("artifacts");
    Suite.LabChunkAdmissionTests("artifacts");
    Suite.LabChunkVerifyTests("artifacts");
    Suite.LabChunkSinkTests("artifacts");
    Suite.LabChunkVectorTests("artifacts");
    Suite.LabChunkVolumeTests("artifacts");
    Suite.ChunkKeyCompatibilityTests();
    Suite.LabWorkspaceImportTests("artifacts");
    Suite.LabWorkspaceSourceTests("artifacts");
    Suite.LabPageViewTests("artifacts");
    return 0;
}
if(args is ["live-large"]){Suite.LabLargeCycleTests("artifacts");return 0;}
if(args is ["live-long"])
{
    Suite.LabSingleChunkLayoutTests("artifacts");
    Suite.LabCycleJournalTests("artifacts");
    Suite.LabLongJournalTests("artifacts");
    Suite.LabCycleLongevityTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="live-dispatch")
{
    Suite.LabDispatchTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="live-mount")
{
    Suite.LabLiveMountTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="live-images")
{
    Suite.LabLiveCycleTests("artifacts");
    Suite.LabLiveTargetTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="cycle-mount")
{
    Suite.LabCycleMountTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="fresh-mount")
{
    Suite.LabFreshMountTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="native-drive")
{
    Suite.WorkspaceMountTests("artifacts",project:true);
    return 0;
}
if(args.Length==1 && args[0]=="workspace-mount")
{
    Suite.WorkspaceMountTests("artifacts");
    return 0;
}
if(args is ["workspace-write-meter"]){Suite.MeasureWorkspaceWrites("artifacts");return 0;}
if(args is ["workspace-dense"]){Suite.DenseWorkspace("artifacts");return 0;}
if(args is ["workspace-wide"]){Suite.WideWorkspaceTests();return 0;}
if(args is ["workspace-maintenance"])
{
    Suite.WorkspaceRepackTests("artifacts");
    Suite.WorkspaceMaintenanceTests("artifacts");
    return 0;
}
if(args is ["workspace-deltas"]){Suite.WorkspaceDeltaTests("artifacts");return 0;}
if(args is ["workspace-limits"])
{
    Suite.WorkspaceLimitTests("artifacts");
    Suite.WorkspaceEncodingTests("artifacts");
    Suite.WorkspaceManifestTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="workspace-data")
{
    Suite.WorkspaceLogTests("artifacts");
    Suite.WorkspaceDeltaTests("artifacts");
    Suite.WorkspaceRepackTests("artifacts");
    Suite.WorkspaceMaintenanceTests("artifacts");
    Suite.WorkspaceDataTests("artifacts");
    Suite.WorkspaceLimitTests("artifacts");
    Suite.WorkspaceFileGuardTests("artifacts");
    Suite.WorkspaceManifestTests("artifacts");
    Suite.WorkspaceEncodingTests("artifacts");
    Suite.WorkspaceIdentityTests("artifacts");
    Suite.WorkspaceTreeTests("artifacts");
    Suite.WorkspaceCallbackTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="lab-checkpoint")
{
    Suite.LabCheckpointTests("artifacts");
    Suite.LabTreeTests("artifacts");
    Suite.LabPublishTests("artifacts");
    Suite.LabEditsTests("artifacts");
    Suite.LabProjectionTests("artifacts");
    Suite.LabAuditTests("artifacts");
    Suite.LabFreshCatalogTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="app-drive")
{
    Suite.WindowsAppDriveTests("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="mount")
{
    Suite.MountCheck("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="stream-mount")
{
    Suite.StreamMountCheck("artifacts");
    return 0;
}
if(args.Length==1 && args[0] is "large" or "large-mount")
{
    Suite.LargeFileChecks("artifacts",args[0]=="large-mount");
    return 0;
}
if(args.Length==1 && args[0] is "activity" or "activity-mount")
{
    Suite.ActivityCheck("artifacts",args[0]=="activity-mount");
    return 0;
}
if(args.Length==1 && args[0] is "read-bench" or "read-bench-lab")
{
    await Suite.ReadBench("artifacts",args[0]=="read-bench-lab");
    return 0;
}
if(args.Length==1 && args[0]=="extent-read")
{
    Suite.ExtentReadChecks("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="stream-claims")
{
    Suite.StreamClaimChecks("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="link-mount")
{
    Suite.LinkMountChecks("artifacts");
    return 0;
}
if(args.Length==1 && args[0]=="stream-claims-mount")
{
    Suite.StreamClaimMountChecks("artifacts");
    return 0;
}
if(args.Length==0 || args[0]=="core" || args[0]=="sample")
{
    Suite.Run(args.Length>1?args[1]:"artifacts",args.Length==0||args[0]!="sample");
    return 0;
}
if(args.Length>0 && args[0]=="snapshots")
{
    Probe.Snapshots(args[1]);
    return 0;
}
if (args.Length>0 && args[0]=="probe")
{
    foreach(var name in args.Skip(1))try{Probe.Inspect(name);}catch(Exception ex){Console.WriteLine(ex);}
    return 0;
}
return 2;
