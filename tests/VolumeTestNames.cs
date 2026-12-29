// Existing experimental fixtures exercise the same transaction compiler as the host.
global using LabCycle=Apfs.Reader.Transactions.VolumeTransaction;
global using LabCycleOrigin=Apfs.Reader.Transactions.VolumeOrigin;
global using LabCycleEntry=Apfs.Reader.Transactions.VolumeEntry;
global using LabCycleRevision=Apfs.Reader.Transactions.VolumeRevision;
global using LabCyclePage=Apfs.Reader.Transactions.ChangedPage;
global using LabCycleStage=Apfs.Reader.Transactions.PublicationStage;
global using LabCycleBatch=Apfs.Reader.Transactions.PublicationBatch;
global using LabLiveCycle=Apfs.Reader.Transactions.WorkspaceWriter;
global using LabSingleChunkLayout=Apfs.Reader.Transactions.SingleChunkLayout;
