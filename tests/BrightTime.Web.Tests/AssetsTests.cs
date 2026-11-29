using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// The asset inventory (D137). The county's organiser enters an asset (a latitude out of range
/// refused), in the neighbourhood its point falls in; imports a CSV of open data (a bad row refused,
/// a second import adding nothing); gives the asset a feature and verifies it. A near twin from the
/// import is offered as a duplicate and merged into it. A photo is private while it waits, public
/// once approved; a rejected one is removed with its file. The neighbourhood's public page shows the
/// verified asset and not a proposed one; closed, it's gone. A provider's admin doesn't reach it.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class AssetsTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    private static string Deg(double d) => d.ToString("0.000000", CultureInfo.InvariantCulture);

    [Fact]
    public async Task An_organiser_enters_imports_verifies_merges_and_reviews_photos()
    {
        RequireDatabase();
        string suffix = YouthEnrolment.Letters();
        string code = await db.ScalarAsync<string>("select code::text from platform.neighbourhood where tenant_id = @t and kind = 'neighbourhood' and boundary is not null order by code limit 1",
            ("t", db.Data.TenantId));
        Guid hood = await db.ScalarAsync<Guid>("select id from platform.neighbourhood where tenant_id = @t and code = @c", ("t", db.Data.TenantId), ("c", code));
        double lat = await db.ScalarAsync<double>("select st_y(st_pointonsurface(boundary::geometry)) from platform.neighbourhood where id = @h", ("h", hood));
        double lon = await db.ScalarAsync<double>("select st_x(st_pointonsurface(boundary::geometry)) from platform.neighbourhood where id = @h", ("h", hood));
        Guid feature = Guid.NewGuid();
        await db.ScalarAsync<int>(
            """
            insert into platform.taxonomy_term (id, tenant_id, vocabulary, code) values (@f, @t, 'asset_feature', @c);
            insert into platform.taxonomy_term_name (term_id, locale, name) values (@f, 'en', @n);
            select 1;
            """,
            ("f", feature), ("t", db.Data.TenantId), ("c", "step_free_" + suffix), ("n", "Step-free " + suffix));
        string name = "Riverside Library " + suffix;

        // The organiser enters one; a latitude out of range is refused.
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/assets")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("assets.");
        (string, string)[] fields =
        [
            ("kind", "library"), ("name", name), ("address", "1 River Road"), ("locality", "Kettle"), ("postal_code", "14850"),
            ("latitude", "123"), ("longitude", Deg(lon)), ("phone", "607-555-0100"), ("website", "https://example.org/library"),
        ];
        (await organiser.PostAsync("/organiser/assets", "create", fields)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(organiser.Html).ShouldContain("Give the latitude (-90 to 90)");
        fields[5] = ("latitude", Deg(lat));
        string made = (await organiser.PostAsync("/organiser/assets", "create", fields)).Headers.Location!.PathAndQuery;
        made.ShouldEndWith("?done=created");
        string page = made[..made.IndexOf('?', StringComparison.Ordinal)];
        Guid asset = Guid.Parse(page[(page.LastIndexOf('/') + 1)..]);
        (await db.ScalarAsync<string>("select status || '/' || source || '/' || neighbourhood_id::text from landscape.asset where id = @a", ("a", asset)))
            .ShouldBe($"proposed/organiser_entry/{hood}");

        // A CSV of open data: a near twin, and a row with no name refused; importing it again adds nothing.
        string reference = "lib-" + suffix;
        string csv = "kind,name,latitude,longitude,source_ref\n"
                     + $"library,\"Riverside Libary {suffix}\",{Deg(lat + 0.0002)},{Deg(lon)},{reference}\n"
                     + $"park,,{Deg(lat)},{Deg(lon)},park-{suffix}\n";
        await organiser.GetAsync("/organiser/assets");
        (await organiser.PostFileAsync("/organiser/assets", "import", ("file", "assets.csv", Encoding.UTF8.GetBytes(csv), "text/csv"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        string imported = Shown(organiser.Html);
        imported.ShouldContain("added 1, skipped 0 already there, refused 1");
        imported.ShouldContain("Line 3");
        await organiser.GetAsync("/organiser/assets");
        await organiser.PostFileAsync("/organiser/assets", "import", ("file", "assets.csv", Encoding.UTF8.GetBytes(csv), "text/csv"));
        Shown(organiser.Html).ShouldContain("added 0, skipped 1 already there");
        Guid twin = await db.ScalarAsync<Guid>("select id from landscape.asset where source_ref = @r", ("r", reference));

        // A feature, then verified.
        (await organiser.GetAsync(page)).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("assets.");
        (await organiser.PostAsync(page, "features", ("feature", feature.ToString()))).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=features");
        await organiser.GetAsync(page);
        (await organiser.PostAsync(page, "verify")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=verified");
        (await db.ScalarAsync<string>("select status || '/' || confidence from landscape.asset where id = @a", ("a", asset))).ShouldBe("verified/authoritative");

        // The twin is offered as a duplicate, and merged into this one.
        await organiser.GetAsync(page);
        Shown(organiser.Html).ShouldContain("Riverside Libary " + suffix);
        (await organiser.PostAsync(page, "keep-this-" + twin)).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=merged");
        (await db.ScalarAsync<string>("select status from landscape.asset where id = @a", ("a", twin))).ShouldBe("duplicate");
        (await db.ScalarAsync<long>("select count(*) from landscape.asset_merge where kept_asset_id = @k and merged_asset_id = @m", ("k", asset), ("m", twin))).ShouldBe(1);

        // Photos: private while waiting, public once approved; a rejected one goes, with its file.
        await organiser.GetAsync(page);
        (await organiser.PostFileAsync(page, "photo", ("photo", "front.png", Png(600), "image/png"), ("caption", "The front door")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=photo_added");
        await organiser.GetAsync(page);
        await organiser.PostFileAsync(page, "photo", ("photo", "crowd.png", Png(640), "image/png"), ("caption", ""));
        Guid kept = await db.ScalarAsync<Guid>("select id from landscape.asset_photo where asset_id = @a and caption = 'The front door'", ("a", asset));
        Guid gone = await db.ScalarAsync<Guid>("select id from landscape.asset_photo where asset_id = @a and caption is null", ("a", asset));
        Guid keptMedia = await db.ScalarAsync<Guid>("select media_id from landscape.asset_photo where id = @p", ("p", kept));
        Guid goneMedia = await db.ScalarAsync<Guid>("select media_id from landscape.asset_photo where id = @p", ("p", gone));

        using Browser anyone = db.NewBrowser();
        (await anyone.GetAsync("/media/" + keptMedia)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "private while it waits");
        (await organiser.GetAsync("/organiser/asset-photos/" + kept)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await organiser.GetAsync("/organiser/assets/photos")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("assets.");
        (await organiser.PostAsync("/organiser/assets/photos", "approve-" + kept)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/assets/photos?done=photo_approved");
        await organiser.GetAsync("/organiser/assets/photos");
        (await organiser.PostAsync("/organiser/assets/photos", "reject-" + gone, ("reason", "A child's face in the doorway.")))
            .Headers.Location!.PathAndQuery.ShouldBe("/organiser/assets/photos?done=photo_rejected");
        (await anyone.GetAsync("/media/" + keptMedia)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await db.ScalarAsync<long>("select count(*) from platform.media_object where id = @m", ("m", goneMedia))).ShouldBe(0);
        (await db.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'landscape.asset_photo.rejected' and @p = any(subject_ids)", ("p", gone)))
            .ShouldBe(1);

        // The neighbourhood's public page shows it, with its feature, and not a proposed one.
        string proposed = "Quiet Garden " + suffix;
        await organiser.GetAsync("/organiser/assets");
        await organiser.PostAsync("/organiser/assets", "create", ("kind", "park"), ("name", proposed), ("latitude", Deg(lat)), ("longitude", Deg(lon)));
        (await anyone.GetAsync("/neighbourhoods/" + code)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string hoodPage = Shown(anyone.Html);
        hoodPage.ShouldContain(name);
        hoodPage.ShouldContain("Step-free " + suffix);
        hoodPage.ShouldNotContain(proposed);
        anyone.Html.ShouldContain("/media/" + keptMedia);

        // Closed, it's gone from the page.
        await organiser.GetAsync(page);
        (await organiser.PostAsync(page, "close")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=closed");
        await anyone.GetAsync("/neighbourhoods/" + code);
        Shown(anyone.Html).ShouldNotContain(name);

        // A provider's admin doesn't reach the inventory.
        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage refused = await provider.GetAsync("/organiser/assets");
        refused.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        refused.Headers.Location!.ToString().ShouldContain("/access-denied");
    }

    /// <summary>A grey square PNG.</summary>
    private static byte[] Png(int side)
    {
        using MemoryStream png = new();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)side);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)side);
        header[8] = 8;
        Chunk(png, "IHDR", header);
        using MemoryStream packed = new();
        using (ZLibStream z = new(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (int y = 0; y < side; y++)
            {
                z.WriteByte(0);
                z.Write(Enumerable.Repeat((byte)0x80, side).ToArray());
            }
        }

        Chunk(png, "IDAT", packed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();

        static void Chunk(Stream to, string type, byte[] data)
        {
            byte[] length = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
            to.Write(length);
            byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
            to.Write(typed);
            uint crc = 0xFFFFFFFF;
            foreach (byte b in typed)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
                }
            }

            byte[] check = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(check, ~crc);
            to.Write(check);
        }
    }
}
