using Companion.Protocol;

public sealed class ApprovalTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static readonly Approval Request = new(Approval.Practice, Guid.NewGuid(), "local-lab", "lab-operator",
        new string('A',64), new string('B',64), new string('C',64), Now, Now.AddHours(2), 30, 30);

    [Fact]
    public void AcceptsOneExactDestinationAndEnoughTime()
    {
        Request.Check(Approval.Practice, "local-lab", Now);
        Assert.Throws<InvalidDataException>(() => Request.Check(Approval.Practice, "other-lab", Now));
        Assert.Throws<InvalidDataException>(() => Request.Check(Approval.Practice, "local-lab", Now.AddMinutes(61)));
        Assert.Throws<InvalidDataException>(() => Request.Check(Approval.Practice, "local-lab", Now.AddMinutes(-2)));
    }

    [Fact]
    public void PracticeEvidenceCannotAuthorizeAConnectedChange()
    {
        Assert.Throws<InvalidDataException>(() => Request.Check(Approval.Connected, "local-lab", Now));
    }
}
