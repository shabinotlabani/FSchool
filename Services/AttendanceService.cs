using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using _2Korriku.Data;
using _2Korriku.Models;
using Microsoft.EntityFrameworkCore;

namespace _2Korriku.Services;

public class AttendanceService(ApplicationDbContext db, TimeProvider? clock=null)
{
    private DateTime Now => (clock??TimeProvider.System).GetUtcNow().UtcDateTime;
    private async Task<DateTime> Deadline(TeamAttendance saved)
    {
        var firstSave=await db.AttendanceChanges.Where(x=>x.TeamAttendanceId==saved.Id).MinAsync(x=>(DateTime?)x.CreatedAt)??saved.UpdatedAt;
        return BillingClock.UtcDate(BillingClock.LocalDate(firstSave).AddDays(1));
    }
    internal async Task<TrainingTeam> Team(int id, string role, string actor)
    {
        if(role is not ("head" or "assistant")) throw new UnauthorizedAccessException();
        var user=await db.Users.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==actor);
        if(user==null || UserAdministrationService.IsDisabled(user)) throw new UnauthorizedAccessException();
        var roles=await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ur.UserId==actor select r.Name).ToListAsync();
        var team=await db.TrainingTeams.AsNoTracking().Include(x=>x.FootballField).SingleOrDefaultAsync(x=>x.Id==id);
        var assigned=team!=null&&await db.CoachTeams.AnyAsync(x=>x.TrainingTeamId==id&&x.UserId==actor);
        if(team==null || (!roles.Contains(Roles.Admin) && (!roles.Contains(Roles.Coach) || (role=="head"?team.CoachId!=actor:team.CoachId==actor||(team.AssistantCoachId!=actor&&!assigned)))))
            throw new UnauthorizedAccessException();
        return team;
    }
    private static string Token(IEnumerable<AttendancePlayerInput> players) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(players.OrderBy(x=>x.StudentId).Select(x=>new{x.StudentId,x.Name})))));
    private Task<List<AttendancePlayerInput>> Roster(int teamId) => db.Students.AsNoTracking().Where(x=>x.TrainingTeamId==teamId && x.IsActive)
        .OrderBy(x=>x.FirstName).ThenBy(x=>x.LastName).ThenBy(x=>x.Id).Select(x=>new AttendancePlayerInput{StudentId=x.Id,Name=x.FirstName+" "+x.LastName,Notes=x.Notes,ParentPhone=x.ParentPhone,ParentName=x.ParentName}).ToListAsync();
    public async Task<AttendanceModel> LoadAsync(int teamId, string role, DateOnly date, string actor)
    {
        if(date<new DateOnly(1900,1,1)||date>BillingClock.Today) throw new ValidationException("Zgjidhni datë deri sot.");
        var team=await Team(teamId,role,actor);
        var saved=await db.TeamAttendances.AsNoTracking().Include(x=>x.Players).ThenInclude(x=>x.Student).Include(x=>x.SavedBy).SingleOrDefaultAsync(x=>x.TrainingTeamId==teamId&&x.Date==date);
        var players=saved==null||date==BillingClock.Today?await Roster(teamId):saved.Players.Where(x=>x.Student?.IsActive==true).OrderBy(x=>x.StudentName).ThenBy(x=>x.StudentId)
            .Select(x=>new AttendancePlayerInput{StudentId=x.StudentId,Name=x.StudentName,Present=x.Present,Notes=x.Student?.Notes,ParentPhone=x.Student?.ParentPhone,ParentName=x.Student?.ParentName}).ToList();
        if(saved!=null&&date==BillingClock.Today)
            foreach(var player in players)player.Present=saved.Players.SingleOrDefault(x=>x.StudentId==player.StudentId)?.Present;
        var deadline=saved==null?(DateTime?)null:await Deadline(saved);
        var currentPlayers=await db.Students.Where(s=>s.IsActive&&s.TrainingTeamId==teamId).Select(s=>s.Id).ToListAsync();
        foreach(var player in players)player.CanChangeGroup=currentPlayers.Contains(player.StudentId);
        var medical=await new PlayerCareService(db).TrainingNotices(currentPlayers,date);
        foreach(var player in players)player.CareStatus=medical.SingleOrDefault(x=>x.StudentId==player.StudentId);
        if(players.Count>0){
            var ids=players.Select(x=>x.StudentId).ToList();
            var sport=await new SportDevelopmentService(db).Sport();
            var development=await db.DevelopmentRecords.AsNoTracking()
                .Where(x=>x.Sport==sport&&ids.Contains(x.StudentId)&&(x.Kind=="Profile"||x.Kind=="Measurements"))
                .OrderByDescending(x=>x.Date).ThenByDescending(x=>x.Id).ToListAsync();
            var byPlayer=development.ToLookup(x=>x.StudentId);
            foreach(var player in players){
                var records=byPlayer[player.StudentId];
                player.PlayerRole=records.Where(x=>x.Kind=="Profile"&&x.Values.ContainsKey("PlayerRole"))
                    .FirstOrDefault()?.Values.GetValueOrDefault("PlayerRole");
                player.PlayerRole=DevelopmentSections.RoleLabel(player.PlayerRole);
                player.LastMeasurementDate=records.Where(x=>x.Kind=="Measurements"&&x.Values.Any(v=>v.Key is "Weight" or "Height" or "ArmSpan" && !string.IsNullOrWhiteSpace(v.Value)))
                    .Select(x=>(DateOnly?)x.Date).FirstOrDefault();
            }
            var positions=await new BillingService(db).GetFinancialPositionsAsync();
            foreach(var player in players) player.Debt=positions.GetValueOrDefault(player.StudentId)?.Debt??0;
        }
        var today=BillingClock.Today;
        var historyFrom=today.AddDays(-14);
        return new(){TeamId=teamId,CoachRole=role,Date=date,TeamName=team.Name,FieldName=team.FootballField?.Name??team.Location,
            EditableUntil=deadline,IsLocked=deadline.HasValue&&Now>=deadline.Value,
            Revision=saved?.Revision??Guid.Empty,RosterToken=Token(players),Players=players,SavedAt=saved?.UpdatedAt,
            SavedBy=saved?.SavedBy==null?null:$"{saved.SavedBy.FirstName} {saved.SavedBy.LastName}",
            History=await db.TeamAttendances.AsNoTracking().Include(x=>x.Players).Where(x=>(x.TrainingTeamId==teamId||x.Players.Any(p=>currentPlayers.Contains(p.StudentId)))&&x.Date>=historyFrom&&x.Date<today).OrderByDescending(x=>x.Date).ToListAsync()};
    }
    public async Task SaveAsync(AttendanceModel model, string actor)
    {
        Validator.ValidateObject(model,new(model),true);
        foreach(var player in model.Players) Validator.ValidateObject(player,new(player),true);
        await using var tx=await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(20260929, 2004)");
        await db.Database.ExecuteSqlRawAsync(TeamService.LockSql);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(20260929, 2022)");
        var team=await Team(model.TeamId,model.CoachRole,actor);
        var saved=await db.TeamAttendances.Include(x=>x.Players).ThenInclude(x=>x.Student).SingleOrDefaultAsync(x=>x.TrainingTeamId==model.TeamId&&x.Date==model.Date);
        if(saved!=null && Now>=await Deadline(saved)) throw new InvalidOperationException("Ka përfunduar dita e ruajtjes së parë. Prezenca nuk mund të ndryshohet.");
        if(saved==null && !team.IsActive) throw new InvalidOperationException("Ekipi nuk është aktiv.");
        if((saved?.Revision??Guid.Empty)!=model.Revision) throw new InvalidOperationException("Lista është ruajtur ndërkohë nga një trajner. Rihapeni para ndryshimit.");
        var roster=saved==null||model.Date==BillingClock.Today?await Roster(model.TeamId):saved.Players.Where(x=>x.Student?.IsActive==true).Select(x=>new AttendancePlayerInput{StudentId=x.StudentId,Name=x.StudentName}).ToList();
        if(Token(roster)!=model.RosterToken || !roster.Select(x=>x.StudentId).Order().SequenceEqual(model.Players.Select(x=>x.StudentId).Order()))
            throw new InvalidOperationException("Lojtarët e ekipit kanë ndryshuar. Rihapni listën e prezencës.");
        var restrictions=await new PlayerCareService(db).TrainingNotices(roster.Select(x=>x.StudentId).ToList(),model.Date);
        var blocked=restrictions.Where(x=>x.Status=="Unavailable"&&model.Players.Any(p=>p.StudentId==x.StudentId&&p.Present==true)).ToList();
        if(blocked.Count>0)throw new InvalidOperationException("Nuk mund të shënohet Prezent gjatë pushimit mjekësor: "+string.Join(", ",roster.Where(x=>blocked.Any(b=>b.StudentId==x.StudentId)).Select(x=>x.Name))+".");
        if(saved==null){saved=new(){TrainingTeamId=model.TeamId,Date=model.Date!.Value};db.TeamAttendances.Add(saved);
            saved.Players=roster.Select(x=>new AttendancePlayer{StudentId=x.StudentId,StudentName=x.Name}).ToList();}
        // Preserve departed players as historical records; update only the current roster.
        foreach(var row in roster){
            var player=saved.Players.SingleOrDefault(x=>x.StudentId==row.StudentId);
            if(player==null){player=new(){StudentId=row.StudentId,StudentName=row.Name};saved.Players.Add(player);}
            player.Present=model.Players.Single(x=>x.StudentId==row.StudentId).Present!.Value;
        }
        saved.Revision=Guid.NewGuid();saved.UpdatedAt=Now;saved.SavedById=actor;saved.CoachRole=model.CoachRole;
        db.AttendanceChanges.Add(new(){TeamAttendance=saved,ActorId=actor,CreatedAt=saved.UpdatedAt,Snapshot=JsonSerializer.Serialize(new{model.CoachRole,Players=saved.Players.Select(x=>new{x.StudentId,x.StudentName,x.Present})})});
        await db.SaveChangesAsync();await tx.CommitAsync();
    }
}
