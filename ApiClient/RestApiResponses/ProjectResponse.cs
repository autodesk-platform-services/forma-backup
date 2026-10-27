using System.Text.Json;
using System.Text.Json.Serialization;

namespace FormaBackup.ApiClient.RestApiResponses;

public class ProjectResponse
{
    [JsonPropertyName("data")] public ProjectResponseProject Data { get; set; }
}

public class ProjectResponseProject
{
    [JsonPropertyName("type")] public string Type { get; set; }

    [JsonPropertyName("id")] public string Id { get; set; }

    [JsonPropertyName("attributes")] public ProjectResponseDataProjectAttributes Attributes { get; set; }

    [JsonPropertyName("relationships")] public ProjectResponseDataProjectRelationships Relationships { get; set; }
}

public class ProjectResponseDataProjectAttributes
{
    [JsonPropertyName("name")] public string Name { get; set; }
}

public class ProjectResponseDataProjectRelationships
{
    [JsonPropertyName("rootFolder")] public ProjectResponseDataProjectRelationshipsRootFolder RootFolder { get; set; }
}

public class ProjectResponseDataProjectRelationshipsRootFolder
{
    [JsonPropertyName("data")] public ProjectResponseDataProjectRelationshipsRootFolderData Data { get; set; }
}

public class ProjectResponseDataProjectRelationshipsRootFolderData
{
    [JsonPropertyName("id")] public string Id { get; set; }
}