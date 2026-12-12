# AdaskoTheBeAsT.Storage

Segregated, streaming-first storage abstractions and 16 modular provider packages for .NET (`net10.0` and `net11.0`).

## Packages

- `AdaskoTheBeAsT.Storage.Abstractions` — Segregated capability interfaces (`IReadStorage`, `IWriteStorage`, `ILocalFileStorage`, `IObjectTagStorage`, `IServerSideCopyStorage`, `IPresignedUploadStorage`), named store resolution (`IStorageStoreResolver`), composite fan-out (`CompositeWriteStorage`), and composite failover (`CompositeReadStorage`).
- Cloud object & file stores:
  - `AdaskoTheBeAsT.Storage.FileSystem`
  - `AdaskoTheBeAsT.Storage.AzureBlob`
  - `AdaskoTheBeAsT.Storage.AzureFiles`
  - `AdaskoTheBeAsT.Storage.AwsS3`
  - `AdaskoTheBeAsT.Storage.GoogleCloud`
- Collaboration & cloud drive stores:
  - `AdaskoTheBeAsT.Storage.SharePoint`
  - `AdaskoTheBeAsT.Storage.OneDrive`
  - `AdaskoTheBeAsT.Storage.GoogleDrive`
  - `AdaskoTheBeAsT.Storage.Dropbox`
  - `AdaskoTheBeAsT.Storage.Box`
- Network protocol & artifact repository stores:
  - `AdaskoTheBeAsT.Storage.Sftp`
  - `AdaskoTheBeAsT.Storage.Ftp`
  - `AdaskoTheBeAsT.Storage.Smb`
  - `AdaskoTheBeAsT.Storage.WebDav`
  - `AdaskoTheBeAsT.Storage.Artifactory`
  - `AdaskoTheBeAsT.Storage.NuGet`
