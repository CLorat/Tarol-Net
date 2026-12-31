using Tarol.Queries;

namespace Tarol.Caching.Tests;

public sealed class PageKeyTests
{
    private static PageKey KeyOf(ListQuery query)
    {
        ListQueryPlan<AuctionRow>.Create(query).TryGetValue(out ListQueryPlan<AuctionRow>? plan).ShouldBeTrue();
        return PageKey.Of(plan!);
    }

    [Fact]
    public void The_key_starts_with_the_tenant_then_the_projection_and_its_version()
    {
        var key = KeyOf(new ListQuery(Lab.TenantA) { Sort = "ends_at", Descending = true, Filters = [new("status", AuctionStatus.Open)], Limit = 20, Count = true });

        key.Tenant.ShouldBe(Lab.TenantA);
        key.Projection.ShouldBe("auction-list");
        key.Version.ShouldBe(1);
        key.Query.ShouldBe("s8:-ends_at;f6:status;=1:0;a-;o0;l20;c1");    // the enum in its stored form
    }

    [Fact]
    public void Values_are_length_prefixed_so_no_value_can_forge_another_query()
    {
        var one = KeyOf(new ListQuery(Lab.TenantA) { Filters = [new("seller", "a;f5:title=1:x"), new("title", "y")] });
        var two = KeyOf(new ListQuery(Lab.TenantA) { Filters = [new("seller", "a"), new("title", "x;f5:title=1:y")] });
        var nul = KeyOf(new ListQuery(Lab.TenantA) { Filters = [new("seller", null)] });
        var dash = KeyOf(new ListQuery(Lab.TenantA) { Filters = [new("seller", "-")] });

        one.ShouldNotBe(two);
        nul.ShouldNotBe(dash);
    }

    [Fact]
    public void Equal_queries_give_equal_keys_whatever_the_filter_order_and_the_value_form()
    {
        var at = Lab.Now;
        var one = KeyOf(new ListQuery(Lab.TenantA) { Filters = [new("seller", "ada"), new("ends_at", at)] });
        var two = KeyOf(new ListQuery(Lab.TenantA) { Filters = [new("ends_at", at.ToOffset(TimeSpan.FromHours(2))), new("seller", "ada")] });

        two.ShouldBe(one);
        KeyOf(new ListQuery(Lab.TenantA) { Offset = 3, After = null }).ShouldNotBe(KeyOf(new ListQuery(Lab.TenantA)));
    }

    [Fact]
    public void Two_callers_of_one_tenant_with_different_scopes_never_share_a_page()
    {
        var (one, two) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var plain = KeyOf(new ListQuery(Lab.TenantA));
        var parent = KeyOf(new ListQuery(Lab.TenantA).Within(ListScope.In(SetFilter.IdColumn, [one, two])));
        var sameParent = KeyOf(new ListQuery(Lab.TenantA).Within(ListScope.In(SetFilter.IdColumn, [two, one, two])));
        var otherParent = KeyOf(new ListQuery(Lab.TenantA).Within(ListScope.In(SetFilter.IdColumn, [one])));
        var nobody = KeyOf(new ListQuery(Lab.TenantA).Within(ListScope.None));

        sameParent.ShouldBe(parent);                                        // order and duplicates do not matter
        new[] { plain, parent, otherParent, nobody }.Distinct().Count().ShouldBe(4);
        nobody.Query.ShouldBe("s2:id;i2:id;n0;a-;o0;l50;c0");
    }

    [Fact]
    public void Two_queries_that_differ_only_by_a_range_never_share_a_page()
    {
        var plain = KeyOf(new ListQuery(Lab.TenantA));
        var atLeast = KeyOf(new ListQuery(Lab.TenantA) { Ranges = [new("highest_bid", RangeBound.AtLeast, 10m)] });
        var atMost = KeyOf(new ListQuery(Lab.TenantA) { Ranges = [new("highest_bid", RangeBound.AtMost, 10m)] });
        var higher = KeyOf(new ListQuery(Lab.TenantA) { Ranges = [new("highest_bid", RangeBound.AtLeast, 20m)] });
        var both = KeyOf(new ListQuery(Lab.TenantA) { Ranges = [new("highest_bid", RangeBound.AtMost, 30m), new("highest_bid", RangeBound.AtLeast, 10m)] });
        var bothSwapped = KeyOf(new ListQuery(Lab.TenantA) { Ranges = [new("highest_bid", RangeBound.AtLeast, 10m), new("highest_bid", RangeBound.AtMost, 30m)] });

        new[] { plain, atLeast, atMost, higher, both }.Distinct().Count().ShouldBe(5);
        bothSwapped.ShouldBe(both);                                         // the order of the ranges does not matter
        plain.Query.ShouldBe("s2:id;a-;o0;l50;c0");                         // no range: the key of before
    }

    [Fact]
    public void Two_queries_that_differ_only_by_a_searched_text_never_share_a_page()
    {
        static ListQuery Search(params TextFilter[] texts) => new(Lab.TenantA) { Texts = texts };
        var vase = new TextFilter("vase", ["title"]);
        var ada = new TextFilter("ada", ["seller"]);

        KeyOf(Search(new TextFilter("lot", ["title"]))).ShouldNotBe(KeyOf(Search(vase)));
        new[] { KeyOf(Search()), KeyOf(Search(vase)), KeyOf(Search(ada)), KeyOf(Search(vase, ada)), KeyOf(Search(new TextFilter("vase", ["title", "seller"]))) }.Distinct().Count().ShouldBe(5);
        KeyOf(Search(ada, vase)).ShouldBe(KeyOf(Search(vase, ada)));         // all must hold, in whatever order
        KeyOf(Search(new TextFilter("", ["title"]))).ShouldBe(KeyOf(Search()));
    }

    [Fact]
    public void A_page_with_facets_never_shares_a_key_with_the_page_without_them()
    {
        var plain = KeyOf(new ListQuery(Lab.TenantA));
        var status = KeyOf(new ListQuery(Lab.TenantA) { Facets = ["status"] });
        var seller = KeyOf(new ListQuery(Lab.TenantA) { Facets = ["seller"] });
        var both = KeyOf(new ListQuery(Lab.TenantA) { Facets = ["status", "seller"] });
        var swapped = KeyOf(new ListQuery(Lab.TenantA) { Facets = ["seller", "status"] });

        new[] { plain, status, seller, both, swapped }.Distinct().Count().ShouldBe(5);   // the answer lists them in the asked order
        KeyOf(new ListQuery(Lab.TenantA) { Facets = ["status", "Status"] }).ShouldBe(status);   // a column once, by name or member
        status.Query.ShouldBe("s2:id;g6:status;a-;o0;l50;c0");
    }
}
