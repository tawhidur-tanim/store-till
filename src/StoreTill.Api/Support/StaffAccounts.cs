using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace StoreTill.Api.Support;

/// <summary>Head office staff who can open the support pages.</summary>
public class StaffAccounts(DbContextOptions<StaffAccounts> options) : IdentityDbContext<IdentityUser>(options);
