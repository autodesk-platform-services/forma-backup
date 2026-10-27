using System.Text.Json;
using System.Text.Json.Serialization;

namespace FormaBackup.ApiClient.RestApiResponses;

public class FolderContentsResponse
{
    [JsonPropertyName("links")] public FolderContentsResponseLinks Links { get; set; }

    [JsonPropertyName("data")] public List<FolderContentsResponseData> Data { get; set; }

    [JsonPropertyName("included")] public List<FolderContentsResponseIncluded> Included { get; set; }
}

public class FolderContentsResponseLinks
{
    [JsonPropertyName("self")] public FolderContentsResponseLink Self { get; set; }

    [JsonPropertyName("first")] public FolderContentsResponseLink First { get; set; }

    [JsonPropertyName("next")] public FolderContentsResponseLink Next { get; set; }
}

public class FolderContentsResponseLink
{
    [JsonPropertyName("href")] public string Href { get; set; }
}

public class FolderContentsResponseDataAttributesExtensionSchema
{
    [JsonPropertyName("href")] public string Href { get; set; }
}

public class FolderContentsResponseData
{
    [JsonPropertyName("type")] public string Type { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; }
    [JsonPropertyName("attributes")] public FolderContentsResponseDataAttributes Attributes { get; set; }
    [JsonPropertyName("relationships")] public FolderContentsResponseRelationships Relationships { get; set; }
}

public class FolderContentsResponseDataAttributesExtension
{
    [JsonPropertyName("type")] public string Type { get; set; }

    [JsonPropertyName("version")] public string Version { get; set; }

    [JsonPropertyName("schema")] public FolderContentsResponseDataAttributesExtensionSchema Schema { get; set; }

    [JsonPropertyName("data")] public FolderContentsResponseDataAttributesExtensionData Data { get; set; }
}

public class FolderContentsResponseDataAttributesExtensionData
{
    [JsonPropertyName("sourceFileName")] public string SourceFileName { get; set; }

    [JsonPropertyName("visibleTypes")] public string[] VisibleTypes { get; set; }

    [JsonPropertyName("allowedTypes")] public string[] AllowedTypes { get; set; }

    [JsonPropertyName("namingStandardIds")] public string[] NamingStandardIds { get; set; }
}

public class FolderContentsResponseDataAttributes
{
    [JsonPropertyName("name")] public string Name { get; set; }

    [JsonPropertyName("displayName")] public string DisplayName { get; set; }

    [JsonPropertyName("createTime")] public DateTime CreateTime { get; set; }

    [JsonPropertyName("createUserId")] public string CreateUserId { get; set; }

    [JsonPropertyName("createUserName")] public string CreateUserName { get; set; }

    [JsonPropertyName("lastModifiedTime")] public DateTime LastModifiedTime { get; set; }

    [JsonPropertyName("lastModifiedUserId")] public string LastModifiedUserId { get; set; }

    [JsonPropertyName("lastModifiedUserName")] public string LastModifiedUserName { get; set; }

    [JsonPropertyName("lastModifiedTimeRollup")]
    public DateTime LastModifiedTimeRollup { get; set; }

    [JsonPropertyName("path")] public string Path { get; set; }

    [JsonPropertyName("objectCount")] public int ObjectCount { get; set; }

    [JsonPropertyName("hidden")] public bool Hidden { get; set; }

    [JsonPropertyName("extension")] public FolderContentsResponseDataAttributesExtension Extension { get; set; }
}

public class FolderContentsResponseIncluded
{
    [JsonPropertyName("type")] public string Type { get; set; }

    [JsonPropertyName("id")] public string Id { get; set; }

    [JsonPropertyName("attributes")] public FolderContentsResponseIncludedAttributes Attributes { get; set; }

    [JsonPropertyName("relationships")] public FolderContentsResponseIncludeRelationships Relationships { get; set; }
}

public class FolderContentsResponseIncludedAttributes
{
    [JsonPropertyName("name")] public string Name { get; set; }

    [JsonPropertyName("displayName")] public string DisplayName { get; set; }

    [JsonPropertyName("createTime")] public DateTime CreateTime { get; set; }

    [JsonPropertyName("createUserId")] public string CreateUserId { get; set; }

    [JsonPropertyName("createUserName")] public string CreateUserName { get; set; }

    [JsonPropertyName("lastModifiedTime")] public DateTime LastModifiedTime { get; set; }

    [JsonPropertyName("lastModifiedUserId")] public string LastModifiedUserId { get; set; }

    [JsonPropertyName("lastModifiedUserName")] public string LastModifiedUserName { get; set; }

    [JsonPropertyName("versionNumber")] public int VersionNumber { get; set; }

    [JsonPropertyName("storageSize")] public long StorageSize { get; set; }

    [JsonPropertyName("fileType")] public string FileType { get; set; }

    [JsonPropertyName("hidden")] public bool Hidden { get; set; }

    [JsonPropertyName("reserved")] public bool Reserved { get; set; }

    [JsonPropertyName("reservedTime")] public DateTime? ReservedTime { get; set; }

    [JsonPropertyName("reservedUserId")] public string ReservedUserId { get; set; }

    [JsonPropertyName("reservedUserName")] public string ReservedUserName { get; set; }
}

public class FolderContentsResponseIncludeRelationships
{
    [JsonPropertyName("storage")] public FolderContentsResponseIncludeRelationshipsStorage Storage { get; set; }
}

public class FolderContentsResponseIncludeRelationshipsStorage
{
    [JsonPropertyName("data")] public FolderContentsResponseIncludeRelationshipsStorageData Data { get; set; }

    [JsonPropertyName("meta")] public FolderContentsResponseIncludeRelationshipsStorageMeta Meta { get; set; }
}

public class FolderContentsResponseIncludeRelationshipsStorageMeta
{
    [JsonPropertyName("link")] public FolderContentsResponseLink Link { get; set; }
}

public class FolderContentsResponseIncludeRelationshipsStorageData
{
    [JsonPropertyName("type")] public string Type { get; set; }
    [JsonPropertyName("id")] public string Id { get; set; }
}

public class FolderContentsResponseRelationships
{
    [JsonPropertyName("parent")] public FolderContentsResponseRelationshipsParent Parent { get; set; }

    [JsonPropertyName("tip")] public FolderContentsResponseRelationshipsTip Tip { get; set; }
}

public class FolderContentsResponseRelationshipsParent
{
    [JsonPropertyName("data")] public FolderContentsResponseRelationshipsParentData Data { get; set; }
}

public class FolderContentsResponseRelationshipsParentData
{
    [JsonPropertyName("type")] public string Type { get; set; }

    [JsonPropertyName("id")] public string Id { get; set; }
}

public class FolderContentsResponseRelationshipsTip
{
    [JsonPropertyName("data")] public FolderContentsResponseRelationshipsTipData Data { get; set; }
}

public class FolderContentsResponseRelationshipsTipData
{
    [JsonPropertyName("type")] public string Type { get; set; }

    [JsonPropertyName("id")] public string Id { get; set; }
}
