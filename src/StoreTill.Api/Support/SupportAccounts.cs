using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace StoreTill.Api.Support;

public class SupportAccounts(DbContextOptions<SupportAccounts> options) : IdentityDbContext<IdentityUser>(options);
