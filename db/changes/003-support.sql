-- The tables ASP.NET Core Identity uses for staff accounts. The names are its own.
create table AspNetRoles (
    Id nvarchar(450) not null,
    Name nvarchar(256) null,
    NormalizedName nvarchar(256) null,
    ConcurrencyStamp nvarchar(max) null,
    constraint PK_AspNetRoles primary key (Id)
);

create table AspNetUsers (
    Id nvarchar(450) not null,
    UserName nvarchar(256) null,
    NormalizedUserName nvarchar(256) null,
    Email nvarchar(256) null,
    NormalizedEmail nvarchar(256) null,
    EmailConfirmed bit not null,
    PasswordHash nvarchar(max) null,
    SecurityStamp nvarchar(max) null,
    ConcurrencyStamp nvarchar(max) null,
    PhoneNumber nvarchar(max) null,
    PhoneNumberConfirmed bit not null,
    TwoFactorEnabled bit not null,
    LockoutEnd datetimeoffset null,
    LockoutEnabled bit not null,
    AccessFailedCount int not null,
    constraint PK_AspNetUsers primary key (Id)
);

create table AspNetRoleClaims (
    Id int not null identity,
    RoleId nvarchar(450) not null,
    ClaimType nvarchar(max) null,
    ClaimValue nvarchar(max) null,
    constraint PK_AspNetRoleClaims primary key (Id),
    constraint FK_AspNetRoleClaims_AspNetRoles_RoleId foreign key (RoleId) references AspNetRoles (Id) on delete cascade
);

create table AspNetUserClaims (
    Id int not null identity,
    UserId nvarchar(450) not null,
    ClaimType nvarchar(max) null,
    ClaimValue nvarchar(max) null,
    constraint PK_AspNetUserClaims primary key (Id),
    constraint FK_AspNetUserClaims_AspNetUsers_UserId foreign key (UserId) references AspNetUsers (Id) on delete cascade
);

create table AspNetUserLogins (
    LoginProvider nvarchar(450) not null,
    ProviderKey nvarchar(450) not null,
    ProviderDisplayName nvarchar(max) null,
    UserId nvarchar(450) not null,
    constraint PK_AspNetUserLogins primary key (LoginProvider, ProviderKey),
    constraint FK_AspNetUserLogins_AspNetUsers_UserId foreign key (UserId) references AspNetUsers (Id) on delete cascade
);

create table AspNetUserRoles (
    UserId nvarchar(450) not null,
    RoleId nvarchar(450) not null,
    constraint PK_AspNetUserRoles primary key (UserId, RoleId),
    constraint FK_AspNetUserRoles_AspNetRoles_RoleId foreign key (RoleId) references AspNetRoles (Id) on delete cascade,
    constraint FK_AspNetUserRoles_AspNetUsers_UserId foreign key (UserId) references AspNetUsers (Id) on delete cascade
);

create table AspNetUserTokens (
    UserId nvarchar(450) not null,
    LoginProvider nvarchar(450) not null,
    Name nvarchar(450) not null,
    Value nvarchar(max) null,
    constraint PK_AspNetUserTokens primary key (UserId, LoginProvider, Name),
    constraint FK_AspNetUserTokens_AspNetUsers_UserId foreign key (UserId) references AspNetUsers (Id) on delete cascade
);

create index IX_AspNetRoleClaims_RoleId on AspNetRoleClaims (RoleId);

create unique index RoleNameIndex on AspNetRoles (NormalizedName) where NormalizedName is not null;

create index IX_AspNetUserClaims_UserId on AspNetUserClaims (UserId);

create index IX_AspNetUserLogins_UserId on AspNetUserLogins (UserId);

create index IX_AspNetUserRoles_RoleId on AspNetUserRoles (RoleId);

create index EmailIndex on AspNetUsers (NormalizedEmail);

create unique index UserNameIndex on AspNetUsers (NormalizedUserName) where NormalizedUserName is not null;

insert into AspNetRoles (Id, Name, NormalizedName)
values (N'support', N'Support', N'SUPPORT'),
       (N'admin', N'Admin', N'ADMIN');

-- Who made a code, set up or blocked a till, and when.
create table dbo.till_events
(
    id      bigint identity not null constraint pk_till_events primary key,
    till_id int             not null constraint fk_till_events_tills references dbo.tills (id),
    what    varchar(30)     not null,
    who     nvarchar(256)   not null,
    at      datetime2(3)    not null constraint df_till_events_at default sysutcdatetime(),
    index ix_till_events_till (till_id, at)
);
