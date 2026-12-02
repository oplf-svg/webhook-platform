using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Platform.Tests;

/// <summary>Events as GitHub sends them, shortened, and signed as GitHub signs. Written on its own, so that a mistake in our check is not repeated here.</summary>
static class GitHubEvents
{
    public static JsonNode Run(
        long id = 46147271160, int attempt = 1, string status = "in_progress", string? conclusion = null, string updated = "2026-12-01T02:21:09Z",
        string repository = "oplf-svg/cloud-labs", string name = "nightly-destroy", string? fork = null) =>
        new JsonObject
        {
            ["action"] = status == "completed" ? "completed" : status == "in_progress" ? "in_progress" : "requested",
            ["workflow_run"] = new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["node_id"] = "WFR_kwLOexample",
                ["head_branch"] = "main",
                ["head_sha"] = "03d1d37a5b8c0d1e2f3a4b5c6d7e8f9a0b1c2d3e",
                ["path"] = ".github/workflows/nightly-destroy.yml",
                ["display_title"] = "nightly-destroy",
                ["run_number"] = 9,
                ["event"] = "schedule",
                ["status"] = status,
                ["conclusion"] = conclusion,
                ["workflow_id"] = 210000000,
                ["html_url"] = $"https://github.com/{repository}/actions/runs/{id}",
                ["pull_requests"] = new JsonArray(),
                ["created_at"] = "2026-12-01T02:17:41Z",
                ["updated_at"] = updated,
                ["run_attempt"] = attempt,
                ["run_started_at"] = "2026-12-01T02:17:44Z",
                ["actor"] = new JsonObject { ["login"] = "oplf-svg", ["type"] = "User" },
                ["head_repository"] = new JsonObject { ["full_name"] = fork ?? repository },
            },
            ["workflow"] = new JsonObject { ["id"] = 210000000, ["name"] = name, ["path"] = ".github/workflows/nightly-destroy.yml" },
            ["repository"] = new JsonObject { ["id"] = 1, ["name"] = repository.Split('/')[1], ["full_name"] = repository, ["private"] = false },
            ["sender"] = new JsonObject { ["login"] = "oplf-svg", ["type"] = "User" },
        };

    public static string Sign(byte[] secret, byte[] body) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(secret, body));

    public static string NewId() => Guid.NewGuid().ToString("D");
}
