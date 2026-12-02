using FluentValidation.TestHelper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using RentNearBy.Api.Validators;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Plans;

// ONE billing cycle for Stay, Taxi and Seeker: 1 month (04 S1, rows 56, 57, 61). CycleMonths stays on the wire, always 1.
public class PlanCyclesOneMonthTests
{
    [Fact]
    public void One_month_is_the_only_cycle()
    {
        Assert.Equal(new short[] { 1 }, PlanCycles.All);
        Assert.Equal(1, PlanCycles.Month);
        Assert.True(PlanCycles.IsValid(1));
        Assert.Equal(30, PlanCycles.DaysOf(1));
        Assert.Equal("CycleMonths must be 1", PlanCycles.InvalidMessage);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(-1)]
    public void Any_other_cycle_is_refused_by_quote_and_order(int months)
    {
        Assert.False(PlanCycles.IsValid(months));
        new QuoteRequestValidator().TestValidate(new QuoteRequest(TestIds.StayPlus, months, null))
            .ShouldHaveValidationErrorFor(x => x.CycleMonths).WithErrorMessage(PlanCycles.InvalidMessage);
        new CreatePlanOrderRequestValidator().TestValidate(new CreatePlanOrderRequest(TestIds.StayPlus, months, null))
            .ShouldHaveValidationErrorFor(x => x.CycleMonths).WithErrorMessage(PlanCycles.InvalidMessage);
    }

    [Fact]
    public void One_month_passes_quote_and_order()
    {
        new QuoteRequestValidator().TestValidate(new QuoteRequest(TestIds.StayPlus, 1, null)).ShouldNotHaveValidationErrorFor(x => x.CycleMonths);
        new CreatePlanOrderRequestValidator().TestValidate(new CreatePlanOrderRequest(TestIds.StayPlus, 1, null)).ShouldNotHaveValidationErrorFor(x => x.CycleMonths);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(12)]
    public void Admin_cannot_save_a_longer_price(int months)
    {
        var request = Requests.UpsertPlan() with { Prices = [new PlanPriceInput(1, 299, null, true, "cycle-1m", "trial-7d"), new PlanPriceInput(months, 799, null, true, "cycle-b")] };
        var result = new UpsertPlanRequestValidator().TestValidate(request);
        Assert.Contains(result.Errors, e => e.ErrorMessage == PlanCycles.InvalidMessage);
    }

    [Fact]
    public void The_seeded_request_has_one_price()
    {
        var request = Requests.UpsertPlan();
        Assert.Equal(1, Assert.Single(request.Prices!).CycleMonths);
        new UpsertPlanRequestValidator().TestValidate(request).ShouldNotHaveAnyValidationErrors();
    }

    // "Save %" and "per month about" went with the longer cycles.
    [Fact]
    public void Catalog_price_has_no_per_month_or_saving_member()
    {
        var members = typeof(PlanPriceDto).GetProperties().Select(p => p.Name).OrderBy(n => n).ToList();
        Assert.Equal(new[] { "CycleMonths", "PlayBasePlanId", "PlayTrialOfferId", "PriceInr" }, members);
    }

    [Fact]
    public void The_default_test_catalog_has_one_monthly_price_per_paid_plan()
    {
        var plan = CatalogPlanBuilder.Plus().Build();
        var price = Assert.Single(plan.Prices);
        Assert.Equal(((short)1, "cycle-1m"), (price.CycleMonths, price.PlayBasePlanId));
    }

    // Acceptance 6: the longer cycles are gone from the code (the unknown-base-plan fallback of the Play sync stays).
    [Theory]
    [InlineData("cycle-3m")]
    [InlineData("cycle-12m")]
    [InlineData("Price3m")]
    [InlineData("Price12m")]
    [InlineData("SavePercent")]
    [InlineData("PerMonthInr")]
    [InlineData("1, 3 or 12")]
    public void Longer_cycles_are_gone_from_the_code(string word)
    {
        foreach (var project in new[] { "RentNearBy.Api", "RentNearBy.Core" })
            foreach (var (path, text) in OutingModel.Sources(project))
                Assert.False(text.Contains(word, StringComparison.Ordinal), $"{path}: {word}");
        foreach (var (path, text) in OutingModel.Sources("RentNearBy.Infrastructure").Where(f => !f.Path.Contains("Migrations", StringComparison.Ordinal)))
            Assert.False(text.Contains(word, StringComparison.Ordinal), $"{path}: {word}");
    }

    // V3-SUB-08: the table refuses a longer price too, so a seed edit or hand SQL cannot sell 90 or 360 days.
    [Fact]
    public void The_price_table_accepts_only_one_month()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite()).Options);
        var check = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(RentNearBy.Core.Entities.PlanPrice))!.GetCheckConstraints()
            .Single(c => c.Name == "ck_planprices_cycle");
        Assert.Equal("\"CycleMonths\" = 1", check.Sql);

        var migrations = Path.Combine(RentNearBy.Tests.Trips.CompletionCounterGuardTests.Root(), "RentNearBy.Infrastructure", "Migrations");
        foreach (var file in Directory.GetFiles(migrations, "*.cs"))
        {
            var text = File.ReadAllText(file);
            if (!text.Contains("ck_planprices_cycle", StringComparison.Ordinal)) continue;
            Assert.Contains("\"ck_planprices_cycle\", \"\\\"CycleMonths\\\" = 1\"", text);
            Assert.DoesNotContain("IN (1, 3, 12)", text);
        }
    }

    [Fact]
    public void Unknown_base_plan_fallback_is_kept()
    {
        var sync = OutingModel.Sources("RentNearBy.Infrastructure", "Services").Single(f => f.Path.EndsWith("PlayBillingSyncService.cs", StringComparison.Ordinal)).Text;
        Assert.Contains("FindPrice(", sync);
        Assert.Contains("OrderBy(p => p.CycleMonths)", sync);
    }
}
