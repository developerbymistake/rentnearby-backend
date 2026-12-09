using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.SeekerOnly;

namespace RentNearBy.Tests.Social.OfficialChat;

public class OfficialChatTests
{
    [Theory]
    [InlineData("hello", "hello")]
    [InlineData("  hello  ", "hello")]
    public void Body_is_trimmed(string input, string expected) => Assert.Equal(expected, OfficialChatRules.CleanBody(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_body_is_refused(string? input) => Assert.Null(OfficialChatRules.CleanBody(input));

    [Fact]
    public void Body_limit_is_500_after_trim()
    {
        Assert.NotNull(OfficialChatRules.CleanBody(new string('a', 500)));
        Assert.NotNull(OfficialChatRules.CleanBody(" " + new string('a', 500) + " "));
        Assert.Null(OfficialChatRules.CleanBody(new string('a', 501)));
        Assert.Equal(SocialLimits.ChatTextMax, OfficialChatRules.BodyMax);
    }

    [Fact]
    public void Default_welcome_fits_the_body_rule() => Assert.NotNull(OfficialChatRules.CleanBody(OfficialChatRules.DefaultWelcome));

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("  ", true, null)]
    [InlineData("https://bakhli.app/events", true, "https://bakhli.app/events")]
    [InlineData("  https://bakhli.app/x?a=1  ", true, "https://bakhli.app/x?a=1")]
    [InlineData("http://bakhli.app", false, null)]
    [InlineData("javascript:alert(1)", false, null)]
    [InlineData("bakhli.app/events", false, null)]
    [InlineData("https://user:pw@bakhli.app", false, null)]
    [InlineData("https://", false, null)]
    [InlineData("https://a.com/x\0y", false, null)]
    [InlineData("https://a.com/x y", false, null)]
    [InlineData("https://a.com/x\ny", false, null)]
    public void Link_is_empty_or_an_https_address(string? input, bool ok, string? expected)
    {
        Assert.Equal(ok, OfficialChatRules.TryCleanLink(input, out var clean));
        Assert.Equal(expected, clean);
    }

    [Fact]
    public void Link_limit_is_300()
    {
        var url = "https://a.co/" + new string('x', SocialLimits.OfficialChatLinkMax - 13);
        Assert.Equal(SocialLimits.OfficialChatLinkMax, url.Length);
        Assert.True(OfficialChatRules.TryCleanLink(url, out _));
        Assert.False(OfficialChatRules.TryCleanLink(url + "y", out _));
    }

    [Theory]
    [InlineData("a\0b")]
    [InlineData("a\u0007b")]
    public void A_control_character_refuses_the_body(string input) => Assert.Null(OfficialChatRules.CleanBody(input));

    [Fact]
    public void Line_breaks_and_tabs_stay_allowed() => Assert.Equal("a\n\tb", OfficialChatRules.CleanBody("a\n\tb"));

    [Fact]
    public void Delete_and_welcome_edit_have_their_own_admin_caps()
    {
        var a = Guid.NewGuid();
        Assert.Equal(30, OfficialChatRules.AdminDelete(a).Max);
        Assert.Equal(10, OfficialChatRules.AdminWelcomeEdit(a).Max);
        Assert.NotEqual(OfficialChatRules.AdminDelete(a).Key, OfficialChatRules.AdminWelcomeEdit(a).Key);
        Assert.NotEqual(OfficialChatRules.AdminSend(a).Key, OfficialChatRules.AdminDelete(a).Key);
    }

    [Fact]
    public void Admin_send_cap_is_five_per_hour_per_admin()
    {
        var a = Guid.NewGuid();
        var limit = OfficialChatRules.AdminSend(a);
        Assert.Equal(5, limit.Max);
        Assert.Equal(TimeSpan.FromHours(1), limit.Window);
        Assert.NotEqual(limit.Key, OfficialChatRules.AdminSend(Guid.NewGuid()).Key);
    }

    [Theory]
    [InlineData(null, 30, 50, 30)]
    [InlineData(0, 30, 50, 1)]
    [InlineData(500, 30, 50, 50)]
    [InlineData(7, 30, 50, 7)]
    public void Page_size_is_clamped(int? limit, int def, int max, int expected) => Assert.Equal(expected, OfficialChatRules.ClampPage(limit, def, max));

    [Fact]
    public void Visibility_is_the_welcome_current_at_sign_up_or_a_message_after_join_and_never_deleted()
    {
        var v = OfficialChatService.VisibleRows("@me");
        Assert.Contains("w.\"IsWelcome\" AND w.\"DeletedAt\" IS NULL", v);
        Assert.Contains("w.\"AudienceFrom\" IS NULL OR w.\"AudienceFrom\" <= j.\"CreatedAt\"", v);
        Assert.Contains("w.\"SupersededAt\" IS NULL OR w.\"SupersededAt\" > j.\"CreatedAt\"", v);
        Assert.Contains("NOT m.\"IsWelcome\" AND m.\"DeletedAt\" IS NULL", v);
        Assert.Contains("m.\"CreatedAt\" >= (SELECT j.\"CreatedAt\" FROM \"Users\" j WHERE j.\"Id\" = @me)", v);
        Assert.Contains("UNION ALL", v);
        foreach (var sql in new[] { OfficialChatService.LatestSql, OfficialChatService.AfterSql, OfficialChatService.MetaSql })
            Assert.Contains(v, sql);
    }

    [Fact]
    public void Unread_counts_visible_rows_past_the_marker_with_a_cap()
    {
        var sql = OfficialChatService.UnreadOf("@me");
        Assert.Contains("o.\"Seq\" > COALESCE((SELECT r.\"LastReadSeq\" FROM \"OfficialChatReads\" r WHERE r.\"UserId\" = @me), 0)", sql);
        Assert.Contains($"LIMIT {OfficialChatRules.UnreadCap}", sql);
        Assert.Contains(OfficialChatService.VisibleRows("@me"), sql);
        Assert.Contains("ANY(@users)", OfficialChatService.UnreadManySql);
        Assert.Contains("u.\"IsActive\" AND u.\"RoleId\"", OfficialChatService.UnreadManySql);
        Assert.Contains("\"ChatOfficial\"", SocialProfileService.MeCountsSql);
    }

    [Fact]
    public void Unread_statement_of_the_chat_list_adds_the_official_count()
    {
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Services", "Social", "SocialChatService.Read.cs"));
        Assert.Contains("OfficialChatService.UnreadManyAsync(db, users, ct)", src);
    }

    [Fact]
    public void Read_marker_only_moves_forward_and_stays_within_the_stored_messages()
    {
        Assert.Contains("GREATEST(\"OfficialChatReads\".\"LastReadSeq\", EXCLUDED.\"LastReadSeq\")", OfficialChatService.ReadSql);
        Assert.Contains("LEAST(@seq, COALESCE((SELECT max(m.\"Seq\") FROM \"OfficialChatMessages\" m), 0))", OfficialChatService.ReadSql);
        Assert.Contains("GREATEST(0,", OfficialChatService.ReadSql);
        Assert.Contains("ON CONFLICT (\"UserId\")", OfficialChatService.ReadSql);
        Assert.Contains("ON CONFLICT (\"UserId\") DO UPDATE SET \"Muted\" = EXCLUDED.\"Muted\"", OfficialChatService.MuteSql);
    }

    [Fact]
    public void Welcome_is_inserted_once_and_without_burning_an_identity_value()
    {
        Assert.Contains("WHERE NOT EXISTS (SELECT 1 FROM \"OfficialChatMessages\" w WHERE w.\"IsWelcome\" AND w.\"SupersededAt\" IS NULL)", OfficialChatService.EnsureWelcomeSql);
        Assert.Contains("ON CONFLICT DO NOTHING", OfficialChatService.EnsureWelcomeSql);
        Assert.DoesNotContain("\"Seq\"", OfficialChatService.EnsureWelcomeSql);
    }

    [Fact]
    public void Welcome_edit_supersedes_the_row_and_adds_a_new_one_never_an_update_of_the_body()
    {
        Assert.DoesNotContain("\"Body\"", OfficialChatService.SupersedeWelcomeSql);
        Assert.Contains("SET \"SupersededAt\" = now() WHERE \"IsWelcome\" AND \"SupersededAt\" IS NULL", OfficialChatService.SupersedeWelcomeSql);
        Assert.Contains("CASE WHEN @replacing THEN now() END", OfficialChatService.InsertWelcomeSql);
        Assert.Contains("pg_advisory_xact_lock", OfficialChatService.WelcomeLockSql);
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Services", "Social", "OfficialChatService.cs"));
        var edit = src[src.IndexOf("public async Task<Guid> EditWelcomeAsync", StringComparison.Ordinal)..];
        Assert.True(edit.IndexOf("WelcomeLockSql", StringComparison.Ordinal) < edit.IndexOf("SupersedeWelcomeSql", StringComparison.Ordinal));
        Assert.True(edit.IndexOf("SupersedeWelcomeSql", StringComparison.Ordinal) < edit.IndexOf("InsertWelcomeSql", StringComparison.Ordinal));
    }

    [Fact]
    public void Seeder_creates_the_welcome_through_the_same_statement()
    {
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Data", "DataSeeder.cs"));
        Assert.Contains("OfficialChatService.EnsureWelcomeSql", src);
        Assert.Contains("await SeedOfficialChatWelcomeAsync(db);", src);
    }

    [Fact]
    public void Seqs_commit_in_order_under_one_global_lock_taken_after_the_welcome_lock()
    {
        Assert.Contains("pg_advisory_xact_lock", OfficialChatService.SeqLockSql);
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Services", "Social", "OfficialChatService.cs"));
        foreach (var method in new[] { "public async Task EnsureWelcomeAsync", "public async Task<Guid> EditWelcomeAsync" })
        {
            var body = src[src.IndexOf(method, StringComparison.Ordinal)..];
            Assert.True(body.IndexOf("WelcomeLockSql", StringComparison.Ordinal) < body.IndexOf("SeqLockSql", StringComparison.Ordinal));
        }
        var insert = src[src.IndexOf("InsertAsync(string body", StringComparison.Ordinal)..];
        Assert.True(insert.IndexOf("SeqLockSql", StringComparison.Ordinal) < insert.IndexOf("SendSql", StringComparison.Ordinal));
    }

    [Fact]
    public void Admin_reads_the_current_welcome_on_its_own_route()
    {
        Assert.Contains("w.\"IsWelcome\" AND w.\"SupersededAt\" IS NULL", OfficialChatService.CurrentWelcomeSql);
        Assert.Contains("group.MapGet(\"/official-chat/welcome\", OfficialChatAdminHandlers.Welcome).RequireAuthorization(\"AdminOnly\");",
            File.ReadAllText(Path.Combine(Root(), "RentNearBy.Api", "Endpoints", "SocialAdminEndpoints.cs")));
    }

    [Fact]
    public void Send_counts_active_seekers_and_leaves_identity_columns_to_the_database()
    {
        var sql = OfficialChatService.SendSql;
        Assert.Contains("\"RecipientsAtSend\"", sql);
        Assert.Contains("u.\"IsActive\" AND u.\"RoleId\"", sql);
        Assert.Contains("RETURNING \"Id\", \"Seq\"", sql);
        Assert.DoesNotContain("\"CreatedAt\"", sql);
        Assert.DoesNotContain("IsWelcome", sql);
    }

    [Fact]
    public void Delete_hides_for_everyone_and_never_touches_the_welcome()
    {
        Assert.Contains("SET \"DeletedAt\" = now()", OfficialChatService.DeleteSql);
        Assert.Contains("AND NOT \"IsWelcome\"", OfficialChatService.DeleteSql);
        Assert.Contains("\"DeletedAt\" IS NULL", OfficialChatService.DeleteSql);
    }

    [Fact]
    public void History_is_newest_first_without_deleted_rows_and_counts_reads()
    {
        var sql = OfficialChatService.HistorySql;
        Assert.Contains("ORDER BY o.\"Seq\" DESC", sql);
        Assert.Contains("o.\"DeletedAt\" IS NULL", sql);
        Assert.Contains("rd.\"LastReadSeq\" >= o.\"Seq\"", sql);
        Assert.Contains("\"RecipientsAtSend\"", sql);
    }

    [Fact]
    public void History_read_count_counts_only_readers_who_could_see_the_row()
    {
        var sql = OfficialChatService.HistorySql;
        Assert.Contains("rd.\"LastReadSeq\" >= o.\"Seq\" AND " + OfficialChatService.VisibleAt("rd.\"JoinedAt\""), sql);
        Assert.Contains("JOIN \"Users\" j ON j.\"Id\" = r.\"UserId\"", sql);
        Assert.DoesNotContain("EXISTS", sql);
        Assert.Contains("o.\"SupersededAt\" IS NULL", sql);
    }

    [Fact]
    public void Send_refuses_the_same_body_and_link_from_the_same_admin_within_seconds_under_a_per_admin_lock()
    {
        var sql = OfficialChatService.RecentDuplicateSql;
        Assert.Contains("m.\"CreatedByAdminId\" = @admin", sql);
        Assert.Contains("m.\"Body\" = @body", sql);
        Assert.Contains("m.\"LinkUrl\" IS NOT DISTINCT FROM @link", sql);
        Assert.Contains("NOT m.\"IsWelcome\"", sql);
        Assert.Contains("pg_advisory_xact_lock", OfficialChatService.SendLockSql);
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Api", "Handlers", "OfficialChatAdminHandlers.cs"));
        var send = src[src.IndexOf("Task<IResult> Send(", StringComparison.Ordinal)..];
        Assert.True(send.IndexOf("IsRecentDuplicateAsync(", StringComparison.Ordinal) < send.IndexOf("chat.InsertAsync(", StringComparison.Ordinal));
        Assert.Contains("ConflictResponse(DuplicateMessage)", send);
    }

    [Fact]
    public void History_names_the_sender_through_the_admin_row()
    {
        Assert.Contains("LEFT JOIN \"Admins\" a ON a.\"Id\" = o.\"CreatedByAdminId\"", OfficialChatService.HistorySql);
        Assert.Contains("COALESCE(a.\"Name\", a.\"Email\") AS \"SentBy\"", OfficialChatService.HistorySql);
    }

    [Fact]
    public void Send_and_delete_drop_every_cached_unread_total_before_the_nudge()
    {
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Api", "Handlers", "OfficialChatAdminHandlers.cs"));
        Assert.Equal(2, src.Split("ChatUnreadCache.InvalidateAll();").Length - 1);
        Assert.True(src.IndexOf("ChatUnreadCache.InvalidateAll();", StringComparison.Ordinal) < src.IndexOf("await NudgeAsync(hub, loggers, seq);", StringComparison.Ordinal));
    }

    [Fact]
    public void Send_nudges_before_staging_the_push_and_a_staging_failure_leaves_the_stored_message()
    {
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Api", "Handlers", "OfficialChatAdminHandlers.cs"));
        Assert.True(src.IndexOf("await NudgeAsync(hub, loggers, seq);", StringComparison.Ordinal) < src.IndexOf("await StagePushAsync(", StringComparison.Ordinal));
        var stage = src[src.IndexOf("private static async Task StagePushAsync", StringComparison.Ordinal)..];
        Assert.Contains("CancellationToken.None", stage);
        Assert.Contains("catch (Exception ex)", stage);
        Assert.True(stage.IndexOf("StageOfficialChatAsync", StringComparison.Ordinal) < stage.IndexOf("MarkPushSentAsync", StringComparison.Ordinal));
        Assert.Contains("InsertAsync(body, link, admin, false, ct)", src);
        Assert.Contains("\"PushSent\" = true", OfficialChatService.MarkPushSentSql);
        var fan = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Infrastructure", "Services", "PushFanOut.cs"));
        var official = fan[fan.IndexOf("StageOfficialChatAsync(", StringComparison.Ordinal)..];
        Assert.Contains("SetCommandTimeout(BroadcastTimeoutSeconds)", official[..official.IndexOf("StageBroadcastAsync", StringComparison.Ordinal)]);
    }

    [Fact]
    public void Page_reads_are_keyset_by_seq_with_one_extra_row_and_write_nothing()
    {
        Assert.Contains("o.\"Seq\" < @before", OfficialChatService.LatestSql);
        Assert.Contains("ORDER BY o.\"Seq\" DESC LIMIT @take", OfficialChatService.LatestSql);
        Assert.Contains("o.\"Seq\" > @after", OfficialChatService.AfterSql);
        Assert.Contains("ORDER BY o.\"Seq\" ASC LIMIT @take", OfficialChatService.AfterSql);
        foreach (var sql in new[] { OfficialChatService.LatestSql, OfficialChatService.AfterSql, OfficialChatService.MetaSql })
            Assert.DoesNotContain("INSERT", sql);
    }

    [Fact]
    public void Push_goes_to_outbox_pages_only_skips_muted_and_writes_no_inbox_row()
    {
        var sql = PushFanOut.OfficialChatSql;
        Assert.Contains("INSERT INTO \"OutboxMessages\"", sql);
        Assert.DoesNotContain("NotificationEvents", sql);
        Assert.Contains("COALESCE(oc.\"Muted\", false) = false", sql);
        Assert.Contains("d.\"IsValid\"", sql);
        Assert.Contains("u.\"RoleId\" = @role", sql);
        Assert.Contains("ON CONFLICT (\"Key\") DO NOTHING", sql);
        var id = Guid.NewGuid();
        Assert.StartsWith("oc:", PushFanOut.OfficialChatKeyPrefix(id));
        Assert.NotEqual(PushFanOut.OfficialChatKeyPrefix(id), PushFanOut.NewJobKeyPrefix(id));
        Assert.True((PushFanOut.OfficialChatKeyPrefix(id) + "99999").Length <= 120);
    }

    [Fact]
    public void Push_text_is_fixed_and_never_carries_the_message()
    {
        Assert.False(string.IsNullOrWhiteSpace(OfficialChatRules.PushTitle));
        Assert.DoesNotContain("{", OfficialChatRules.PushBody);
        Assert.Equal("/official-chat", OfficialChatRules.PushRoute);
    }

    [Fact]
    public void Unread_event_carries_official_for_a_plain_and_a_room_event()
    {
        var user = Guid.NewGuid();
        var counts = new Dictionary<Guid, ChatUnreadDto> { [user] = new() { People = 2, Official = 1, Total = 3 } };
        var plain = SocialAfterCommit.UnreadEvents([user], [], counts).Single();
        Assert.Equal(1, ((ChatUnreadDto)plain.Payload).Official);
        var room = SocialAfterCommit.UnreadEvents([user], [(Guid.NewGuid(), 4L, new[] { user })], counts).Single();
        var json = System.Text.Json.JsonSerializer.Serialize(room.Payload);
        Assert.Contains("\"official\":1", json);
        Assert.Contains("\"total\":3", json);
    }

    [Fact]
    public void Hub_event_name_and_group_are_fixed()
    {
        Assert.Equal("OfficialChat", OfficialChatRules.HubEvent);
        Assert.Equal("official_chat", OfficialChatRules.HubGroup);
        var hub = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Api", "Hubs", "ChatHub.cs"));
        Assert.Contains("AddToGroupAsync(Context.ConnectionId, OfficialChatRules.HubGroup)", hub);
        Assert.True(hub.IndexOf("SeekerGate.IsSeeker", StringComparison.Ordinal) < hub.IndexOf("OfficialChatRules.HubGroup", StringComparison.Ordinal));
    }

    [Fact]
    public void Traveller_routes_are_seeker_only_and_admin_routes_admin_only()
    {
        foreach (var key in new[]
                 {
                     "GET /api/v1/social/official-chat/messages", "PUT /api/v1/social/official-chat/read", "PUT /api/v1/social/official-chat/mute",
                 })
            Assert.Contains("SeekerOnly", SeekerRouteTable.Route(key).Policies);
        foreach (var key in new[]
                 {
                     "POST /api/v1/admin/official-chat/messages", "DELETE /api/v1/admin/official-chat/messages/{id:guid}",
                     "GET /api/v1/admin/official-chat/messages", "PUT /api/v1/admin/official-chat/welcome",
                 })
            Assert.Contains("AdminOnly", SeekerRouteTable.Route(key).Policies);
    }

    [Fact]
    public void A_traveller_has_no_write_route_into_the_official_chat()
    {
        var social = SeekerRouteTable.Routes.Keys.Where(k => k.Contains("/social/official-chat")).ToList();
        Assert.Equal(["GET /api/v1/social/official-chat/messages", "PUT /api/v1/social/official-chat/mute", "PUT /api/v1/social/official-chat/read"],
            social.Order(StringComparer.Ordinal).ToList());
    }

    private static ClaimsPrincipal Admin(Guid? id)
        => new(new ClaimsIdentity(id is null ? [] : [new Claim(ClaimTypes.NameIdentifier, id.ToString()!)], "test"));

    private static Task<IResult> Send(string body, string? link, Guid? admin)
        => OfficialChatAdminHandlers.Send(new OfficialChatSendRequest { Body = body, LinkUrl = link }, new DefaultHttpContext { User = Admin(admin) },
            null!, null!, null!, null!, null!, null!, CancellationToken.None);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Send_refuses_an_empty_message(string body)
        => Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Send(body, null, Guid.NewGuid())).StatusCode);

    [Fact]
    public async Task Send_refuses_a_501_character_message()
        => Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Send(new string('a', 501), null, Guid.NewGuid())).StatusCode);

    [Theory]
    [InlineData("http://x.co")]
    [InlineData("javascript:alert(1)")]
    public async Task Send_refuses_a_link_that_is_not_https(string link)
        => Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Send("hi", link, Guid.NewGuid())).StatusCode);

    [Fact]
    public async Task Send_without_an_admin_id_is_unauthorized()
        => Assert.Equal(401, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Send("hi", null, null)).StatusCode);

    [Fact]
    public async Task Welcome_edit_refuses_an_empty_text()
        => Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await OfficialChatAdminHandlers.EditWelcome(
            new OfficialChatWelcomeRequest { Body = " " }, new DefaultHttpContext(), null!, null!, null!, CancellationToken.None)).StatusCode);

    [Fact]
    public void Audit_actions_exist_for_send_delete_and_welcome_edit()
    {
        Assert.Equal("OfficialChatSend", AdminAuditActions.OfficialChatSend);
        Assert.Equal("OfficialChatDelete", AdminAuditActions.OfficialChatDelete);
        Assert.Equal("OfficialChatWelcomeEdit", AdminAuditActions.OfficialChatWelcomeEdit);
        Assert.All(new[] { AdminAuditActions.OfficialChatSend, AdminAuditActions.OfficialChatDelete, AdminAuditActions.OfficialChatWelcomeEdit },
            a => Assert.True(a.Length <= AdminAuditActions.ActionMax));
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Api", "Handlers", "OfficialChatAdminHandlers.cs"));
        foreach (var name in new[] { "OfficialChatSend", "OfficialChatDelete", "OfficialChatWelcomeEdit" })
            Assert.Contains($"AdminAuditActions.{name}", src);
    }

    [Fact]
    public void Official_chat_logs_carry_ids_only()
    {
        var src = File.ReadAllText(Path.Combine(Root(), "RentNearBy.Api", "Handlers", "OfficialChatAdminHandlers.cs"));
        Assert.DoesNotContain("{Body}", src);
        Assert.DoesNotContain("{Link", src);
    }

    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string self = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", "..", ".."));
}
