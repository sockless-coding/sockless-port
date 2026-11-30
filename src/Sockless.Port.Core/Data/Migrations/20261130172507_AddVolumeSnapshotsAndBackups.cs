using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sockless.Port.Data.Migrations;

/// <inheritdoc />
public partial class _20261130172507_AddVolumeSnapshotsAndBackups : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Subject",
            table: "MaintenanceRuns",
            type: "TEXT",
            maxLength: 255,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "VolumeSchedules",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                EndpointId = table.Column<int>(type: "INTEGER", nullable: false),
                VolumeName = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                SnapshotIntervalHours = table.Column<int>(type: "INTEGER", nullable: false),
                SnapshotKeep = table.Column<int>(type: "INTEGER", nullable: false),
                BackupIntervalHours = table.Column<int>(type: "INTEGER", nullable: false),
                BackupKeep = table.Column<int>(type: "INTEGER", nullable: false),
                StopContainers = table.Column<bool>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_VolumeSchedules", x => x.Id);
                table.ForeignKey(
                    name: "FK_VolumeSchedules_Endpoints_EndpointId",
                    column: x => x.EndpointId,
                    principalTable: "Endpoints",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_VolumeSchedules_EndpointId_VolumeName",
            table: "VolumeSchedules",
            columns: new[] { "EndpointId", "VolumeName" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "VolumeSchedules");

        migrationBuilder.DropColumn(
            name: "Subject",
            table: "MaintenanceRuns");
    }
}
