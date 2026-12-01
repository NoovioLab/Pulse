using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Noovio.Pulse.Usage.Migrations;

/// <summary>
/// Benchs lancés sans l'accord du visiteur (bandeau de consentement) : enregistrés sans compte, royaume ni nom.
/// Les lignes existantes ne sont pas anonymes.
/// </summary>
public partial class AnonymousBenches : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "Anonymous",
            table: "bench_events",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Anonymous",
            table: "bench_events");
    }
}
