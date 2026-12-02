using System.Text.Json;
using System.Text.Json.Nodes;
using FluentValidation.TestHelper;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.TaxiRequests;

namespace RentNearBy.Tests.TaxiRequests;

public class TripNameTests
{
    private static readonly string[] Nainital = ["Nainital"];
    private static readonly string[] Haridwar = ["Haridwar"];
    private static readonly string[] Two = ["Nainital", "Haridwar"];















    [Fact]
    public void Chosen_name_is_not_retitled_when_cities_change()
    {
        Assert.Equal(new TripNameResult("My name", true), TripNames.Resolve("My name", true, null, null, Nainital, Two));
    }

    [Fact]
    public void Explicit_title_from_an_old_build_renames_a_chosen_trip()
    {
        Assert.Equal(new TripNameResult("Typed title", true), TripNames.Resolve("My name", true, null, "  Typed   title ", Nainital, Two));
        var longTitle = new string('t', 80);
        Assert.Equal(new TripNameResult(new string('t', 60), true), TripNames.Resolve("My name", true, null, longTitle, Nainital, Two));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200B")]
    [InlineData("!!!")]
    [InlineData("www.spam.example")]
    public void Empty_or_invalid_title_keeps_the_chosen_name(string title)
        => Assert.Equal(new TripNameResult("My name", true), TripNames.Resolve("My name", true, null, title, Nainital, Two));

    [Fact]
    public void Name_still_wins_over_title_on_a_chosen_trip()
        => Assert.Equal(new TripNameResult("New name", true), TripNames.Resolve("My name", true, "New name", "Typed title", Nainital, Two));


    [Fact]
    public void Legacy_default_title_still_follows_the_cities()
    {
        Assert.Equal(new TripNameResult(TripTitles.Default(Two), false),
            TripNames.Resolve(TripTitles.Default(Nainital), false, null, null, Nainital, Two));
        Assert.Equal("Typed", TripNames.Resolve("Typed", false, null, null, Nainital, Two).Title);
    }



}
