using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agent.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddTaskModel : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Model",
            table: "tasks",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ModelRequested",
            table: "tasks",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Model",
            table: "tasks");

        migrationBuilder.DropColumn(
            name: "ModelRequested",
            table: "tasks");
    }
}
