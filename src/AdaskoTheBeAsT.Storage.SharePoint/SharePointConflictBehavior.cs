namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Controls what happens when an upload target already exists.</summary>
public enum SharePointConflictBehavior
{
    Fail,
    Rename,
    Replace,
}
