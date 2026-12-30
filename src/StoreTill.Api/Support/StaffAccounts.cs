using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace StoreTill.Api.Support;

public class StaffAccounts(DbContextOptions<StaffAccounts> options) : IdentityDbContext<IdentityUser>(options);
