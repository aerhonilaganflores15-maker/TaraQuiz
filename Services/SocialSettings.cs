namespace TaraQuiz.Services;

public sealed class SocialSettings
{
    public int MaxMessagesPerHour { get; set; } = 60;
    public int MaxMessagesPerDay { get; set; } = 200;
    public int MessageCooldownSeconds { get; set; } = 1;
    public int MaxMessageLength { get; set; } = 800;
}

public sealed class DuelRewardSettings
{
    public int DailyDuelRoomLimit { get; set; } = 5;
    public int MinQuestionsForRewards { get; set; } = 5;
    public int DefaultQuestionCount { get; set; } = 10;
    public int WinnerBonusCoins { get; set; } = 25;
    public int ParticipationCoins { get; set; } = 10;
    public int FirstWinOfDayBonusCoins { get; set; } = 15;
    public int StreakBonusCoins { get; set; } = 5;
}