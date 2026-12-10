using DashLane.Models;

namespace DashLane.Services;

public interface IMembershipService
{
    Task<Member?> FindAsync(int id);
    string? MemberFilePath(Member member, string? fileName);
}
