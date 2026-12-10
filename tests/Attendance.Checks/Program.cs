using System.Text.Json;
using _2Korriku.Data;
using _2Korriku.Models;
using _2Korriku.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

static void Check(bool value, string message) { if(!value) throw new Exception(message); Console.WriteLine("PASS: "+message); }
var monday=new DateOnly(2026,10,5);
TrainingTeam Scheduled(string name,int day,int start,int end)=>new(){Name=name,Sessions=[new(){Day=day,StartsAt=new(start,0),EndsAt=new(end,0)}]};
var ended=Scheduled("Ended",1,10,12);
var atEnd=CoachSchedule.Order([Scheduled("Tomorrow",2,8,9),ended],BillingClock.UtcDate(monday).AddHours(12));
Check(atEnd[0].Team==ended&&atEnd[0].StartsAt?.Date==monday.ToDateTime(TimeOnly.MinValue)&&atEnd[0].When=="Sot · Përfunduar","Completed training remains visible today at its exact end time");
var late=CoachSchedule.Order([ended],BillingClock.UtcDate(monday.AddDays(1)).AddSeconds(-1)).Single();
Check(late.When=="Sot · Përfunduar","Completed training remains visible through the final second of the day");
var nextDaySchedule=CoachSchedule.Order([ended],BillingClock.UtcDate(monday.AddDays(1))).Single();
Check(nextDaySchedule.StartsAt?.Date==monday.AddDays(7).ToDateTime(TimeOnly.MinValue),"Schedule advances to next week only after the day ends");
var multiple=Scheduled("Multiple",1,10,11);multiple.Sessions.Add(new(){Day=1,StartsAt=new(14,0),EndsAt=new(15,0)});
Check(CoachSchedule.Order([multiple],BillingClock.UtcDate(monday).AddHours(12)).Single().StartsAt?.Hour==14,"A later session today is preferred to an already completed session of the same team");
if(args.Contains("--schedule-only")) return;
var connection=Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
if(string.IsNullOrWhiteSpace(connection)) {
    using var settings=JsonDocument.Parse(File.ReadAllText(Path.Combine(args.Single(),"appsettings.json")));
    connection=settings.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString();
}
var source=new NpgsqlConnectionStringBuilder(connection);
var database="attendance_test_"+Guid.NewGuid().ToString("N");
await using var admin=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(source.ConnectionString){Database="postgres",Pooling=false}.ConnectionString);
await admin.OpenAsync();
await using(var create=new NpgsqlCommand($"CREATE DATABASE \"{database}\"",admin)) await create.ExecuteNonQueryAsync();
try {
    var services=new ServiceCollection();
    services.AddLogging();
    services.AddScoped(_=>new ClubContext{ClubId=1,IsOwner=true});
    services.AddDbContext<ApplicationDbContext>(o=>o.UseNpgsql(new NpgsqlConnectionStringBuilder(source.ConnectionString){Database=database,Pooling=false}.ConnectionString));
    services.AddDefaultIdentity<ApplicationUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
    using var provider=services.BuildServiceProvider();
    var options=provider.GetRequiredService<DbContextOptions<ApplicationDbContext>>();
    ApplicationDbContext Db()=>new(options,new ClubContext{ClubId=1,IsOwner=true});
    int teamId;
    await using(var db=Db()) {
        await db.Database.MigrateAsync();
        db.Users.AddRange(new ApplicationUser{Id="head",UserName="head"},new ApplicationUser{Id="assistant",UserName="assistant"},new ApplicationUser{Id="other",UserName="other"});
        var role=new IdentityRole(Roles.Coach){Id="attendance-coach"};db.Roles.Add(role);
        foreach(var id in new[]{"head","assistant","other"})db.UserRoles.Add(new(){UserId=id,RoleId=role.Id});
        var team=new TrainingTeam{Name="Attendance regression",CoachId="head",AssistantCoachId="assistant",Sessions=[new(){Day=1,StartsAt=new(8,0),EndsAt=new(9,0)}]};
        db.Students.Add(new(){FirstName="Attendance",LastName="Player",DateOfBirth=new(2015,1,1),TrainingTeam=team});
        await db.SaveChangesAsync();teamId=team.Id;
        var player=await db.Students.SingleAsync();
        db.CareEntries.Add(new(){Assignment=new(){StaffId="head",StudentId=player.Id,Kind=Roles.Doctor,AssignedBy="head"},RequestId=Guid.NewGuid(),Date=BillingClock.Today,Subject="Medical notice",TrainingStatus="Unavailable",CreatedAt=DateTime.UtcNow});
        await db.SaveChangesAsync();
    }
    var today=BillingClock.Today;
    // All corrections happen at the final second of the local day, long after training.
    var clock=new TestClock(BillingClock.UtcDate(today.AddDays(1)).AddSeconds(-1));
    foreach(var actor in new[]{"head","assistant","head","assistant"}) {
        var role=actor=="head"?"head":"assistant";
        await using var db=Db();var service=new AttendanceService(db,clock);
        var model=await service.LoadAsync(teamId,role,today,actor);
        Check(!model.IsReadOnly,"Today's list stays editable after training for "+actor);
        var present=model.Players[0].Present!=true;
        model.Players.ForEach(x=>x.Present=present);
        await service.SaveAsync(model,actor);
        var saved=await service.LoadAsync(teamId,role,today,actor);
        Check(saved.Players.All(x=>x.Present==present),"Repeated Prezent/Mungon correction persists for "+actor);
        Check(saved.Players[0].CareStatus?.Status=="Unavailable","Medical notice remains visible without blocking actual attendance");
    }
    await using(var db=Db()) {
        Check(await db.AttendanceChanges.CountAsync()==4,"Every correction retains an audit record");
        var nextDay=new AttendanceService(db,new TestClock(BillingClock.UtcDate(today.AddDays(1))));
        var model=await nextDay.LoadAsync(teamId,"head",today,"head");
        Check(model.IsReadOnly,"Previous day becomes read-only at local midnight");
        try { await nextDay.SaveAsync(model,"head");throw new Exception("Previous day accepted"); }
        catch(InvalidOperationException ex) when(ex.Message.Contains("sotme")) { Console.WriteLine("PASS: Server rejects previous-day edits"); }
        try { await new AttendanceService(db,clock).LoadAsync(teamId,"head",today,"other");throw new Exception("Unassigned coach accepted"); }
        catch(UnauthorizedAccessException) { Console.WriteLine("PASS: Unassigned coach remains blocked"); }
    }
} finally {
    await using var drop=new NpgsqlCommand($"DROP DATABASE \"{database}\" WITH (FORCE)",admin);await drop.ExecuteNonQueryAsync();
}
sealed class TestClock(DateTime now):TimeProvider { public override DateTimeOffset GetUtcNow()=>new(now,TimeSpan.Zero); }
