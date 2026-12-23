// Time-of-day, day-of-week, and context-aware warm welcome messages for the empty chat state.
namespace LocalAgenticHydra.Ui;

public static class WelcomeMessages
{
    private static readonly Random Rng = new();

    private static readonly string[] LateNight =
    [
        "Still up? Let's make it count.",
        "Burning the midnight oil?",
        "Quiet hours are great for building.",
        "Late night session — what are we shipping?",
        "Just you, me, and the late-night focus.",
        "Night owl mode. What's on your mind?",
        "Up past midnight? Let's solve something neat.",
        "Calm night, clear mind. Ready when you are."
    ];

    private static readonly string[] EarlyMorning =
    [
        "Early start! What's first today?",
        "Fresh morning, fresh ideas.",
        "Up before the rush — let's build.",
        "Good early morning. Coffee first?",
        "Quiet morning. Ready to dive in?",
        "First light, clean slate. What's the plan?",
        "Bright and early! Where should we start?",
        "Starting ahead of the day. Let's go."
    ];

    private static readonly string[] Morning =
    [
        "Good morning! What are we working on?",
        "Morning! Ready to tackle something great?",
        "Good morning. Let's make progress today.",
        "Hope your morning's off to a good start.",
        "Morning! Got a task, question, or wild idea?",
        "Good morning — fresh context, ready to help.",
        "Morning! What should we build first?",
        "Good morning! Let's get things moving."
    ];

    private static readonly string[] Afternoon =
    [
        "Good afternoon! What's next on the list?",
        "Afternoon! Need a hand with anything?",
        "Hope your afternoon is going smoothly.",
        "Good afternoon. Ready for the next push?",
        "Afternoon check-in — what are we solving?",
        "Good afternoon! Let's keep the momentum going.",
        "Halfway through the day. What's on your plate?",
        "Afternoon! Drop a prompt whenever you're ready."
    ];

    private static readonly string[] Evening =
    [
        "Good evening! Winding down or building something?",
        "Evening! What's on your mind tonight?",
        "Good evening. Ready for a focused session?",
        "Hope your day went well. What's next?",
        "Evening! Let's wrap up something satisfying.",
        "Good evening — calm hours ahead.",
        "Evening! Got one more idea to explore?",
        "Good evening! Here whenever you're ready."
    ];

    private static readonly string[] Night =
    [
        "Good night, or just getting started?",
        "Cozy night for a quick build.",
        "Late evening focus — what can I help with?",
        "Winding down? Happy to help finish up.",
        "Night session activated. What's the goal?",
        "Quiet night ahead. Let's tinker.",
        "Still got energy? Let's put it to work.",
        "Good evening! Ready for a late-night sprint?"
    ];

    private static readonly string[] MondayExtras =
    [
        "Happy Monday! Ready to kick off the week?",
        "New week, clean slate. What's first?",
        "Monday momentum — let's build something solid.",
        "Fresh week ahead. Where do we start?"
    ];

    private static readonly string[] FridayExtras =
    [
        "Happy Friday! Wrapping anything up?",
        "Almost the weekend — one last push?",
        "Friday mode. Let's ship it clean.",
        "End of the week! What's left on the board?"
    ];

    private static readonly string[] WeekendExtras =
    [
        "Happy weekend! Side-project time?",
        "Weekend tinkering — my favorite kind.",
        "No rush today. What are we exploring?",
        "Relaxed weekend session. What's the idea?",
        "Weekend build mode! Let's have some fun."
    ];

    private static readonly string[] ReturningExtras =
    [
        "Welcome back! What's next?",
        "Good to see you again. Ready when you are.",
        "Back at it — what are we tackling?",
        "Welcome back. Pick up something new?"
    ];

    private static readonly string[] FirstChatExtras =
    [
        "Welcome to Local Agentic Hydra.",
        "Your local workspace is ready. Say hi!",
        "Everything runs right here on your machine.",
        "Fresh install, blank canvas. Let's start."
    ];

    private static readonly string[] WorkspaceExtras =
    [
        "Your workspace is open — ready to dive in.",
        "Ask about any file in your workspace.",
        "Ready to explore, edit, or build in your workspace.",
        "Workspace connected. What should we look at?"
    ];

    public static string Pick(DateTime now, bool hasPreviousChats, bool hasWorkspace)
    {
        var pool = new List<string>(24);

        var hour = now.Hour;
        pool.AddRange(hour switch
        {
            >= 0 and < 5 => LateNight,
            >= 5 and < 8 => EarlyMorning,
            >= 8 and < 12 => Morning,
            >= 12 and < 17 => Afternoon,
            >= 17 and < 21 => Evening,
            _ => Night
        });

        switch (now.DayOfWeek)
        {
            case DayOfWeek.Monday:
                pool.AddRange(MondayExtras);
                break;
            case DayOfWeek.Friday:
                pool.AddRange(FridayExtras);
                break;
            case DayOfWeek.Saturday:
            case DayOfWeek.Sunday:
                pool.AddRange(WeekendExtras);
                break;
        }

        if (hasPreviousChats) pool.AddRange(ReturningExtras);
        else pool.AddRange(FirstChatExtras);

        if (hasWorkspace) pool.AddRange(WorkspaceExtras);

        return pool[Rng.Next(pool.Count)];
    }
}
