using System.Text;
using System.Text.Json.Nodes;
using LANCommander.Epic.Api;
using LANCommander.Epic.Auth;
using LANCommander.Epic.Library;
using LANCommander.Epic.Manifests;

namespace LANCommander.Epic.Tests;

public class LoginTests
{
    [Theory]
    [InlineData("""{"warning":"Do not share this code with any 3rd party service.","redirectUrl":"https://localhost/launcher/authorized?code=0123456789abcdef0123456789abcdef","authorizationCode":"0123456789abcdef0123456789abcdef","exchangeCode":null,"sid":null}""")]
    [InlineData("\"authorizationCode\":\"0123456789abcdef0123456789abcdef\"")]
    [InlineData("https://localhost/launcher/authorized?code=0123456789abcdef0123456789abcdef")]
    [InlineData("  0123456789abcdef0123456789abcdef  ")]
    public void Finds_the_code_in_what_was_pasted(string pasted) =>
        Assert.Equal("0123456789abcdef0123456789abcdef", EpicLogin.ParseCode(pasted));

    [Theory]
    [InlineData("")]
    [InlineData("""{"authorizationCode":null}""")]
    [InlineData("hello")]
    public void Finds_no_code_where_there_is_none(string pasted) => Assert.Null(EpicLogin.ParseCode(pasted));

    [Fact]
    public void Opens_the_launchers_login() =>
        Assert.Equal(
            "https://www.epicgames.com/id/login?redirectUrl=https%3A%2F%2Fwww.epicgames.com%2Fid%2Fapi%2Fredirect%3FclientId%3D34a02cf8f4414e29b15921876da36f9a%26responseType%3Dcode",
            EpicLogin.LoginUrl);

    [Fact]
    public async Task Exchanges_the_code_and_refreshes_as_the_launcher()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json("""
            { "access_token": "eg1~access", "expires_in": 7200, "expires_at": "2026-12-27T16:00:00.000Z",
              "token_type": "bearer", "refresh_token": "eg1~refresh", "refresh_expires": 1987200,
              "refresh_expires_at": "2027-01-19T14:00:00.000Z", "account_id": "abc123", "client_id": "34a02cf8f4414e29b15921876da36f9a",
              "displayName": "Kaktus" }
            """));
        var auth = new EpicAuthClient(new HttpClient(handler));

        var credentials = await auth.ExchangeCodeAsync("0123456789abcdef");

        Assert.Equal("abc123", credentials.AccountId);
        Assert.Equal("Kaktus", credentials.DisplayName);
        Assert.Equal("eg1~access", credentials.AccessToken);
        Assert.Equal(DateTimeOffset.Parse("2027-01-19T14:00:00Z"), credentials.RefreshExpiresOn);

        var request = handler.Requests.Single();
        Assert.Equal("https://account-public-service-prod03.ol.epicgames.com/account/api/oauth/token", request.RequestUri!.ToString());
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal("34a02cf8f4414e29b15921876da36f9a:daafbccc737745039dffe53d94fc76cf",
            Encoding.ASCII.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
        Assert.Equal("grant_type=authorization_code&code=0123456789abcdef&token_type=eg1", handler.Bodies.Single());

        await auth.RefreshAsync(credentials);
        Assert.Equal("grant_type=refresh_token&refresh_token=eg1~refresh&token_type=eg1", handler.Bodies[1]);
    }

    [Fact]
    public async Task Reports_epics_error()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json("""
            { "errorCode": "errors.com.epicgames.account.oauth.authorization_code_not_found",
              "errorMessage": "Sorry the authorization code you supplied was not found." }
            """, System.Net.HttpStatusCode.BadRequest));

        var error = await Assert.ThrowsAsync<EpicApiException>(() => new EpicAuthClient(new HttpClient(handler)).ExchangeCodeAsync("dead"));

        Assert.Equal("errors.com.epicgames.account.oauth.authorization_code_not_found", error.ErrorCode);
        Assert.Contains("was not found", error.Message);
    }
}

public class LibraryTests
{
    private static readonly JsonArray Library = (JsonArray)JsonNode.Parse(File.ReadAllText(ManifestTests.Fixture("library.json")))!;

    /// <summary>A game from Kaktus's library as the catalog describes it, with its live build.</summary>
    private static EpicGame Game(string title)
    {
        var entry = Library.Single(game => ((string?)game!["app_title"])!.StartsWith(title))!;
        var asset = entry["asset_infos"]?["Windows"] is JsonObject windows
            ? new EpicAsset((string)windows["app_name"]!, (string)windows["namespace"]!, (string)windows["catalog_item_id"]!, (string)windows["build_version"]!)
            : null;

        return EpicGame.FromCatalog(entry["metadata"]!, asset, (string?)entry["app_name"]);
    }

    [Fact]
    public void Delores_raises_no_flags()
    {
        var delores = Game("Delores");

        Assert.Equal("fe6c485736bc4ed48c835290ce48099b", delores.AppName);
        Assert.Equal("tulip", delores.Namespace);
        Assert.Equal("1.0.89185-win", delores.BuildVersion);
        Assert.False(delores.IsDlc);
        Assert.Empty(delores.Flags);
    }

    [Theory]
    [InlineData("Borderlands 3", EpicGameFlag.OwnershipToken)]
    [InlineData("Watch Dogs", EpicGameFlag.ThirdPartyLauncher)]
    [InlineData("Watch Dogs", EpicGameFlag.AccessControl)]
    [InlineData("Grand Theft Auto V", EpicGameFlag.NotOffline)]
    [InlineData("Towerfall", EpicGameFlag.AccessControl)]
    [InlineData("Star Wars Squadrons", EpicGameFlag.ThirdPartyLauncher)]
    [InlineData("Star Wars Squadrons", EpicGameFlag.NotInstallable)]
    public void Flags_what_may_keep_a_game_from_working(string title, EpicGameFlag flag) =>
        Assert.Contains(flag, Game(title).Flags);

    [Fact]
    public void A_game_survives_being_saved_and_read_back()
    {
        var game = Game("Watch Dogs");
        var copy = System.Text.Json.JsonSerializer.Deserialize<EpicGame>(System.Text.Json.JsonSerializer.Serialize(game))!;

        Assert.Equal(game.AppName, copy.AppName);
        Assert.Equal(game.Flags.Order(), copy.Flags.Order());
        Assert.Equal(game.ThirdPartyStore, copy.ThirdPartyStore);
        Assert.Equal(game.Images, copy.Images);
    }

    [Fact]
    public void Names_the_third_party_store()
    {
        Assert.Equal("UbisoftConnect", Game("Watch Dogs").ThirdPartyStore);
        Assert.Equal("Origin", Game("Star Wars Squadrons").ThirdPartyStore);
    }

    [Fact]
    public void Knows_a_games_dlc()
    {
        var tyranny = Game("Tyranny");

        Assert.NotEmpty(tyranny.DlcItemIds);
        Assert.Contains(EpicGameFlag.EpicOnlineServices, EpicManifestFlags.Scan(Manifest("Wombat")));
    }

    [Fact]
    public void Finds_an_anti_cheat_in_the_files()
    {
        Assert.DoesNotContain(EpicGameFlag.AntiCheat, EpicManifestFlags.Scan(Manifest("fe6c485736bc4ed48c835290ce48099b")));
        Assert.Empty(EpicManifestFlags.Scan(Manifest("fe6c485736bc4ed48c835290ce48099b")));
    }

    private static EpicManifest Manifest(string name) =>
        EpicManifestReader.ReadFile(ManifestTests.Fixture($"manifests/{name}.manifest"));

    [Fact]
    public void Reads_where_the_manifest_is()
    {
        var location = EpicLauncherClient.ParseManifestLocation(JsonNode.Parse("""
            { "elements": [ { "appName": "fe6c485736bc4ed48c835290ce48099b", "labelName": "Live", "buildVersion": "1.0.89185-win",
                "hash": "d3c984e64202aa", "useSignedUrl": true,
                "manifests": [
                  { "uri": "https://epicgames-download1.akamaized.net/Builds/Org/o-x/abc/default/Delores.manifest",
                    "queryParams": [ { "name": "f_token", "value": "exp=1&acl=*&hmac=00" } ] },
                  { "uri": "https://egdownload.fastly-edge.com/Builds/Org/o-x/abc/default/Delores.manifest" } ] } ] }
            """)!);

        Assert.Equal(
            ["https://epicgames-download1.akamaized.net/Builds/Org/o-x/abc/default/Delores.manifest?f_token=exp=1&acl=*&hmac=00",
             "https://egdownload.fastly-edge.com/Builds/Org/o-x/abc/default/Delores.manifest"],
            location.ManifestUrls);
        Assert.Equal(
            ["https://epicgames-download1.akamaized.net/Builds/Org/o-x/abc/default",
             "https://egdownload.fastly-edge.com/Builds/Org/o-x/abc/default"],
            location.BaseUrls);
        Assert.Empty(location.Secrets);
    }

    [Fact]
    public async Task Builds_the_library_from_assets_catalog_and_owned_items()
    {
        var delores = Library.Single(game => (string?)game!["app_name"] == "fe6c485736bc4ed48c835290ce48099b")!;
        var squadrons = Library.Single(game => (string?)game!["app_name"] == "bobcat")!;

        var handler = new FakeHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/launcher/api/public/assets/Windows" => FakeHttpHandler.Json("""
                [ { "appName": "fe6c485736bc4ed48c835290ce48099b", "labelName": "Live", "buildVersion": "1.0.89185-win",
                    "catalogItemId": "6a398fcd7a464ea1a69fea1f0b0281cc", "namespace": "tulip", "assetId": "fe6c485736bc4ed48c835290ce48099b" },
                  { "appName": "UnrealThing", "buildVersion": "1", "catalogItemId": "x", "namespace": "ue" } ]
                """),
            "/library/api/public/items" => FakeHttpHandler.Json($$"""
                { "records": [
                    { "namespace": "tulip", "catalogItemId": "6a398fcd7a464ea1a69fea1f0b0281cc", "appName": "fe6c485736bc4ed48c835290ce48099b" },
                    { "namespace": "{{(string?)squadrons["metadata"]!["namespace"]}}", "catalogItemId": "{{(string?)squadrons["metadata"]!["id"]}}", "appName": "bobcat" } ],
                  "responseMetadata": { "nextCursor": null } }
                """),
            var path when path.Contains("/namespace/tulip/") => FakeHttpHandler.Json(
                new JsonObject { ["6a398fcd7a464ea1a69fea1f0b0281cc"] = delores["metadata"]!.DeepClone() }.ToJsonString()),
            var path when path.Contains("/bulk/items") => FakeHttpHandler.Json(
                new JsonObject { [(string)squadrons["metadata"]!["id"]!] = squadrons["metadata"]!.DeepClone() }.ToJsonString()),
            _ => FakeHttpHandler.NotFound(),
        });

        var credentials = new EpicCredentials("abc", "Kaktus", "token", DateTimeOffset.MaxValue, "refresh", DateTimeOffset.MaxValue);
        var games = await new EpicLauncherClient(new HttpClient(handler)).GetGamesAsync(credentials);

        Assert.Equal(["Delores: A Thimbleweed Park mini-adventure", "Star Wars Squadrons"], games.Select(game => game.Title));
        Assert.Empty(games[0].Flags);
        Assert.Contains(EpicGameFlag.NotInstallable, games[1].Flags);
        Assert.All(handler.Requests, request => Assert.Equal("bearer token", request.Headers.GetValues("Authorization").Single()));
    }
}

public class ManifestMappingTests
{
    private static readonly JsonArray Library = (JsonArray)JsonNode.Parse(File.ReadAllText(ManifestTests.Fixture("library.json")))!;

    private static EpicGame Game(string appName)
    {
        var entry = Library.Single(game => (string?)game!["app_name"] == appName)!;
        var windows = entry["asset_infos"]!["Windows"]!;

        return EpicGame.FromCatalog(entry["metadata"]!,
            new EpicAsset((string)windows["app_name"]!, (string)windows["namespace"]!, (string)windows["catalog_item_id"]!, (string)windows["build_version"]!));
    }

    [Fact]
    public void Records_the_epic_id_as_the_games_external_id()
    {
        var manifest = EpicManifestReader.ReadFile(ManifestTests.Fixture("manifests/fe6c485736bc4ed48c835290ce48099b.manifest"));
        var game = LANCommander.Epic.Packaging.GameManifestMapper.Map(Game("fe6c485736bc4ed48c835290ce48099b"), manifest, "PC (Microsoft Windows)");

        var id = Assert.Single(game.ExternalIds);
        Assert.Equal("Epic", id.Provider);
        Assert.Equal("fe6c485736bc4ed48c835290ce48099b", id.ExternalId);

        Assert.Equal("1.0.89185-win", game.Version);
        Assert.Equal("PC (Microsoft Windows)", Assert.Single(game.Platforms).Name);

        var action = Assert.Single(game.Actions);
        Assert.Equal("{InstallDir}/Delores.exe", action.Path);
        Assert.Equal("{InstallDir}", action.WorkingDirectory);
    }

    [Fact]
    public void Starts_a_game_in_a_subfolder_from_its_own_folder()
    {
        var manifest = EpicManifestReader.ReadFile(ManifestTests.Fixture("manifests/Wombat.manifest"));
        var game = LANCommander.Epic.Packaging.GameManifestMapper.Map(Game("Wombat"), manifest);

        Assert.Equal("Wombat", game.ExternalIds.Single().ExternalId);
        Assert.Equal("{InstallDir}/en_us/client/bin/pc/wwzRetailEgs.exe", game.Actions.Single().Path);
        Assert.Equal("{InstallDir}/en_us/client/bin/pc", game.Actions.Single().WorkingDirectory);
    }
}
