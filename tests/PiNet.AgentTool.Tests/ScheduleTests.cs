// Tests for the reminders of the model (Go: schedule_tool_test.go).

using System.Text.Json;

namespace PiNet.AgentTool.Tests;

public class ScheduleTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private readonly FakeTime _time = new(new(2026, 1, 5, 14, 0, 0, TimeSpan.FromHours(1)), Berlin);
    private readonly Schedule _schedule;

    public ScheduleTests() => _schedule = new(_time);

    private string Call(string tool, object args) => _schedule.Tools().Single(t => t.Name == "schedule_" + tool)
        .ExecuteAsync("1", JsonSerializer.SerializeToElement(args), null, default).GetAwaiter().GetResult().Content.OfType<TextContent>().Single().Text;

    private string Create(object args) => Call("create", args);

    private string[] Take(double minutes)
    {
        _time.Now += TimeSpan.FromMinutes(minutes);
        var isDue = _schedule.IsDue;
        string[] due = [.. _schedule.TakeDue().Select(r => r.Text)];
        Assert.Equal(isDue, due.Length > 0);
        return due;
    }

    [Fact]
    public void OnceIsOnce()
    {
        Assert.Equal("It is 2026-01-05 14:00 now. Set: reminder-1  2026-01-05 14:10: look", Create(new { text = " look ", in_minutes = 10 }));
        Assert.Contains("14:30: later", Create(new { text = "later", at = "2026-01-05 14:30" }));

        Assert.Empty(Take(9.9));
        Assert.Equal(["look"], Take(0.1));
        Assert.Empty(Take(0));
        Assert.Equal("later", Assert.Single(_schedule.All).Text);
        Assert.Equal(["later"], Take(60 * 24)); // overdue is due
        Assert.Contains("no reminders", Call("list", new { }));
    }

    [Fact]
    public void ARepeatingOneComesOnceAfterALongSleep()
    {
        Create(new { text = "poll", every_minutes = 5 });

        Assert.Empty(Take(4));
        Assert.Equal(["poll"], Take(1));
        Assert.Equal(["poll"], Take(600));
        Assert.Empty(Take(4));
        Assert.Equal(["poll"], Take(1));
        Assert.Contains("every 5 minutes: poll", Call("list", new { }));
    }

    [Fact]
    public void RepeatingOnesWaitWhenNobodyIsThere()
    {
        Create(new { text = "poll", every_minutes = 5 });
        for (var i = 0; i < Schedule.MostAlone; i++)
        {
            Assert.False(_schedule.Waits);
            Assert.Single(Take(5));
        }
        Assert.True(_schedule.Waits);
        Create(new { text = "once", in_minutes = 1 });

        Assert.Equal(["once"], Take(60));
        Assert.Contains("waits until the user writes, every 5 minutes: poll", Call("list", new { }));
        _schedule.UserWrote();
        Assert.Equal(["poll"], Take(0));
        Assert.Contains("15:55, every", Call("list", new { })); // 14:50 + 60 minutes + 5
    }

    [Fact]
    public void AOnceDoesNotCountAsBeingAlone()
    {
        Create(new { text = "poll", every_minutes = 5 });
        for (var i = 0; i < Schedule.MostAlone + 5; i++)
        {
            Create(new { text = "once", in_minutes = 1 });
            Take(1);
            _schedule.UserWrote();
        }
        Assert.False(_schedule.Waits);
        for (var i = 0; i < Schedule.MostAlone + 5; i++)
        {
            Create(new { text = "once", in_minutes = 1 });
            Assert.Contains("once", Take(1));
        }
        Assert.False(_schedule.Waits);
    }

    [Theory]
    [InlineData("2026-07-01 09:05", "2026-07-01T07:05Z")]
    [InlineData("2026-07-01T09:05", "2026-07-01T07:05Z")]
    [InlineData("2026-07-01T09:05:00", "2026-07-01T07:05Z")]
    [InlineData("2026-07-01T09:05:00Z", "2026-07-01T09:05Z")]
    [InlineData("2026-07-01T09:05:00.000Z", "2026-07-01T09:05Z")]
    [InlineData("2026-07-01T09:05:00+09:00", "2026-07-01T00:05Z")]
    [InlineData("2026-10-25 02:30", "2026-10-25T00:30Z")] // comes twice; the first
    public void ATimeIsThatOfTheComputerUnlessItHasAnOffset(string at, string utc)
    {
        Create(new { text = "x", at });

        Assert.Equal(DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture), Assert.Single(_schedule.All).DueAt);
    }

    [Theory]
    [InlineData("""{"text":"x"}""", "exactly one")]
    [InlineData("""{"text":"x","in_minutes":5,"every_minutes":5}""", "exactly one")]
    [InlineData("""{"text":"x","in_minutes":5,"at":"2026-07-01 09:05"}""", "exactly one")]
    [InlineData("""{"text":" ","in_minutes":5}""", "empty")]
    [InlineData("""{"text":"x","in_minutes":0}""", "from 1 to")]
    [InlineData("""{"text":"x","in_minutes":44641}""", "from 1 to 44640")]
    [InlineData("""{"text":"x","every_minutes":4}""", "from 5 to")]
    [InlineData("""{"text":"x","at":"2026-01-05 14:00"}""", "is over: it is 2026-01-05 14:00 now")]
    [InlineData("""{"text":"x","at":"2026-03-29 02:30"}""", "does not exist")]
    [InlineData("""{"text":"x","at":"tomorrow"}""", "must look like")]
    public void WhatCannotBeSetSaysWhy(string args, string why)
    {
        Assert.Contains(why, Assert.Throws<ArgumentException>(() => Create(JsonSerializer.Deserialize<JsonElement>(args))).Message);
        Assert.Empty(_schedule.All);
    }

    [Fact]
    public void NullIsAsIfItWereNotThere() =>
        Assert.Contains("14:05", Create(JsonSerializer.Deserialize<JsonElement>("""{"text":"x","in_minutes":5,"at":null,"every_minutes":null}""")));

    [Fact]
    public void AnIdIsNotUsedAgainAndThereAreNotTooMany()
    {
        for (var i = 0; i < Schedule.MostReminders; i++)
        {
            Create(new { text = "x", in_minutes = 5 });
        }
        Assert.Contains("delete one first", Assert.Throws<ArgumentException>(() => Create(new { text = "x", in_minutes = 5 })).Message);

        Assert.Equal("deleted reminder-20", Call("delete", new { id = "reminder-20" }));
        Assert.Contains("no reminder \"reminder-20\"", Assert.Throws<ArgumentException>(() => Call("delete", new { id = "reminder-20" })).Message);
        Assert.Contains("reminder-21", Create(new { text = "x", in_minutes = 5 }));
    }
}
