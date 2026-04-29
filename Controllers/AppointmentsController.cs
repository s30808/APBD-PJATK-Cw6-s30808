using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Przychodnia.DTOs;
using System.Data;

namespace Przychodnia.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AppointmentsController : ControllerBase
{
    private readonly string _connectionString;

    public AppointmentsController(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection") 
                            ?? throw new InvalidOperationException("Brak Connection Stringa");
    }

    [HttpGet]
    public async Task<IActionResult> GetAppointments([FromQuery] string? status, [FromQuery] string? patientLastName)
    {
        var appointments = new List<AppointmentListDto>();

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(@"
            SELECT a.IdAppointment, a.AppointmentDate, a.Status, a.Reason,
                   p.FirstName + N' ' + p.LastName AS PatientFullName, p.Email AS PatientEmail
            FROM dbo.Appointments a
            JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
            WHERE (@Status IS NULL OR a.Status = @Status)
              AND (@PatientLastName IS NULL OR p.LastName = @PatientLastName)
            ORDER BY a.AppointmentDate;", connection);

        command.Parameters.AddWithValue("@Status", (object?)status ?? DBNull.Value);
        command.Parameters.AddWithValue("@PatientLastName", (object?)patientLastName ?? DBNull.Value);

        await connection.OpenAsync();
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            appointments.Add(new AppointmentListDto
            {
                IdAppointment = reader.GetInt32("IdAppointment"),
                AppointmentDate = reader.GetDateTime("AppointmentDate"),
                Status = reader.GetString("Status"),
                Reason = reader.GetString("Reason"),
                PatientFullName = reader.GetString("PatientFullName"),
                PatientEmail = reader.GetString("PatientEmail")
            });
        }

        return Ok(appointments);
    }

    [HttpGet("{idAppointment:int}")]
    public async Task<IActionResult> GetAppointment(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(@"
            SELECT a.IdAppointment, a.AppointmentDate, a.Status, a.Reason, a.InternalNotes, a.CreatedAt,
                   p.FirstName + N' ' + p.LastName AS PatientFullName, p.Email AS PatientEmail, p.PhoneNumber,
                   d.FirstName + N' ' + d.LastName AS DoctorFullName, d.LicenseNumber,
                   s.Name AS SpecializationName
            FROM dbo.Appointments a
            JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
            JOIN dbo.Doctors d ON d.IdDoctor = a.IdDoctor
            JOIN dbo.Specializations s ON s.IdSpecialization = d.IdSpecialization
            WHERE a.IdAppointment = @Id;", connection);

        command.Parameters.AddWithValue("@Id", idAppointment);

        await connection.OpenAsync();
        await using var reader = await command.ExecuteReaderAsync();

        if (!await reader.ReadAsync())
        {
            return NotFound(new { Message = "Wizyta nie istnieje." });
        }

        var details = new AppointmentDetailsDto
        {
            IdAppointment = reader.GetInt32("IdAppointment"),
            AppointmentDate = reader.GetDateTime("AppointmentDate"),
            Status = reader.GetString("Status"),
            Reason = reader.GetString("Reason"),
            InternalNotes = reader.IsDBNull("InternalNotes") ? null : reader.GetString("InternalNotes"),
            CreatedAt = reader.GetDateTime("CreatedAt"),
            PatientFullName = reader.GetString("PatientFullName"),
            PatientEmail = reader.GetString("PatientEmail"),
            PatientPhoneNumber = reader.GetString("PhoneNumber"),
            DoctorFullName = reader.GetString("DoctorFullName"),
            DoctorLicenseNumber = reader.GetString("LicenseNumber"),
            DoctorSpecialization = reader.GetString("SpecializationName")
        };

        return Ok(details);
    }

    [HttpPost]
    public async Task<IActionResult> CreateAppointment([FromBody] CreateAppointmentRequestDto request)
    {
        if (request.AppointmentDate <= DateTime.UtcNow)
            return BadRequest(new { Message = "Termin wizyty musi być w przyszłości." });

        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 250)
            return BadRequest(new { Message = "Opis jest wymagany (max 250 znaków)." });

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        var patientCmd = new SqlCommand("SELECT COUNT(*) FROM dbo.Patients WHERE IdPatient = @Id AND IsActive = 1", connection);
        patientCmd.Parameters.AddWithValue("@Id", request.IdPatient);
        if ((int)await patientCmd.ExecuteScalarAsync() == 0)
            return BadRequest(new { Message = "Pacjent nie istnieje lub jest nieaktywny." });

        var doctorCmd = new SqlCommand("SELECT COUNT(*) FROM dbo.Doctors WHERE IdDoctor = @Id AND IsActive = 1", connection);
        doctorCmd.Parameters.AddWithValue("@Id", request.IdDoctor);
        if ((int)await doctorCmd.ExecuteScalarAsync() == 0)
            return BadRequest(new { Message = "Lekarz nie istnieje lub jest nieaktywny." });

        var conflictCmd = new SqlCommand(@"
            SELECT COUNT(*) FROM dbo.Appointments 
            WHERE IdDoctor = @IdDoctor AND AppointmentDate = @Date AND Status != 'Cancelled'", connection);
        conflictCmd.Parameters.AddWithValue("@IdDoctor", request.IdDoctor);
        conflictCmd.Parameters.AddWithValue("@Date", request.AppointmentDate);
        if ((int)await conflictCmd.ExecuteScalarAsync() > 0)
            return Conflict(new { Message = "Lekarz ma już zajęty ten termin." });

        var insertCmd = new SqlCommand(@"
            INSERT INTO dbo.Appointments (IdPatient, IdDoctor, AppointmentDate, Status, Reason)
            OUTPUT INSERTED.IdAppointment
            VALUES (@IdPatient, @IdDoctor, @AppointmentDate, 'Scheduled', @Reason)", connection);

        insertCmd.Parameters.AddWithValue("@IdPatient", request.IdPatient);
        insertCmd.Parameters.AddWithValue("@IdDoctor", request.IdDoctor);
        insertCmd.Parameters.AddWithValue("@AppointmentDate", request.AppointmentDate);
        insertCmd.Parameters.AddWithValue("@Reason", request.Reason);

        var newId = (int)await insertCmd.ExecuteScalarAsync();

        return CreatedAtAction(nameof(GetAppointment), new { idAppointment = newId }, new { IdAppointment = newId });
    }

    [HttpPut("{idAppointment:int}")]
    public async Task<IActionResult> UpdateAppointment(int idAppointment, [FromBody] UpdateAppointmentRequestDto request)
    {
        var validStatuses = new[] { "Scheduled", "Completed", "Cancelled" };
        if (!validStatuses.Contains(request.Status))
            return BadRequest(new { Message = "Niepoprawny status wizyty. Dozwolone: Scheduled, Completed, Cancelled." });

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        var checkCmd = new SqlCommand("SELECT Status, AppointmentDate FROM dbo.Appointments WHERE IdAppointment = @Id", connection);
        checkCmd.Parameters.AddWithValue("@Id", idAppointment);
        
        await using var reader = await checkCmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return NotFound(new { Message = "Wizyta nie istnieje." });

        var currentStatus = reader.GetString("Status");
        var currentDate = reader.GetDateTime("AppointmentDate");
        await reader.CloseAsync();

        if (currentStatus == "Completed" && request.AppointmentDate != currentDate)
            return BadRequest(new { Message = "Nie można zmienić terminu zakończonej wizyty." });

        var patientCmd = new SqlCommand("SELECT COUNT(*) FROM dbo.Patients WHERE IdPatient = @Id AND IsActive = 1", connection);
        patientCmd.Parameters.AddWithValue("@Id", request.IdPatient);
        if ((int)await patientCmd.ExecuteScalarAsync() == 0)
            return BadRequest(new { Message = "Pacjent nie istnieje lub jest nieaktywny." });

        var doctorCmd = new SqlCommand("SELECT COUNT(*) FROM dbo.Doctors WHERE IdDoctor = @Id AND IsActive = 1", connection);
        doctorCmd.Parameters.AddWithValue("@Id", request.IdDoctor);
        if ((int)await doctorCmd.ExecuteScalarAsync() == 0)
            return BadRequest(new { Message = "Lekarz nie istnieje lub jest nieaktywny." });

        if (request.AppointmentDate != currentDate)
        {
            var conflictCmd = new SqlCommand(@"
                SELECT COUNT(*) FROM dbo.Appointments 
                WHERE IdDoctor = @IdDoctor AND AppointmentDate = @Date 
                  AND Status != 'Cancelled' AND IdAppointment != @CurrentId", connection);
            
            conflictCmd.Parameters.AddWithValue("@IdDoctor", request.IdDoctor);
            conflictCmd.Parameters.AddWithValue("@Date", request.AppointmentDate);
            conflictCmd.Parameters.AddWithValue("@CurrentId", idAppointment);
            
            if ((int)await conflictCmd.ExecuteScalarAsync() > 0)
                return Conflict(new { Message = "Lekarz ma już zajęty ten termin." });
        }

        var updateCmd = new SqlCommand(@"
            UPDATE dbo.Appointments
            SET IdPatient = @IdPatient, IdDoctor = @IdDoctor, AppointmentDate = @AppointmentDate, 
                Status = @Status, Reason = @Reason, InternalNotes = @InternalNotes
            WHERE IdAppointment = @IdAppointment", connection);

        updateCmd.Parameters.AddWithValue("@IdAppointment", idAppointment);
        updateCmd.Parameters.AddWithValue("@IdPatient", request.IdPatient);
        updateCmd.Parameters.AddWithValue("@IdDoctor", request.IdDoctor);
        updateCmd.Parameters.AddWithValue("@AppointmentDate", request.AppointmentDate);
        updateCmd.Parameters.AddWithValue("@Status", request.Status);
        updateCmd.Parameters.AddWithValue("@Reason", request.Reason);
        updateCmd.Parameters.AddWithValue("@InternalNotes", (object?)request.InternalNotes ?? DBNull.Value);

        await updateCmd.ExecuteNonQueryAsync();

        return Ok(new { Message = "Wizyta zaktualizowana poprawnie." });
    }

    [HttpDelete("{idAppointment:int}")]
    public async Task<IActionResult> DeleteAppointment(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        var checkCmd = new SqlCommand("SELECT Status FROM dbo.Appointments WHERE IdAppointment = @Id", connection);
        checkCmd.Parameters.AddWithValue("@Id", idAppointment);
        
        var statusObj = await checkCmd.ExecuteScalarAsync();
        
        if (statusObj == null)
            return NotFound(new { Message = "Wizyta nie istnieje." });

        if (statusObj.ToString() == "Completed")
            return Conflict(new { Message = "Nie można usunąć zakończonej wizyty." });

        var deleteCmd = new SqlCommand("DELETE FROM dbo.Appointments WHERE IdAppointment = @Id", connection);
        deleteCmd.Parameters.AddWithValue("@Id", idAppointment);
        await deleteCmd.ExecuteNonQueryAsync();

        return NoContent(); 
    }
}