using System.Text.Json;
using System.Text.Json.Serialization;

namespace FormaBackup.ApiClient.RestApiResponses;

/*
 * https://aps.autodesk.com/en/docs/data/v2/reference/http/hubs-hub_id-projects-GET/
 */
public class ProjectsResponse
{
    [JsonPropertyName("links")] public ProjectsResponseLinks Links { get; set; }

    [JsonPropertyName("data")] public List<ProjectResponseProject> Data { get; set; }
}

public class ProjectsResponseLinks
{
    [JsonPropertyName("self")] public ProjectsResponseLink Self { get; set; }

    [JsonPropertyName("first")] public ProjectsResponseLink First { get; set; }

    [JsonPropertyName("next")] public ProjectsResponseLink Next { get; set; }
}

public class ProjectsResponseLink
{
    [JsonPropertyName("href")] public string Href { get; set; }
}