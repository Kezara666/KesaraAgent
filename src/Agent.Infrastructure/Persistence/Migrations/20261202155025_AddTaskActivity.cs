using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agent.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddTaskActivity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Activity",
            table: "tasks",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ContextLimit",
            table: "tasks",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "ContextTrimmed",
            table: "tasks",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<long>(
            name: "ContextUsed",
            table: "tasks",
            type: "bigint",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Activity",
            table: "tasks");

        migrationBuilder.DropColumn(
            name: "ContextLimit",
            table: "tasks");

        migrationBuilder.DropColumn(
            name: "ContextTrimmed",
            table: "tasks");

        migrationBuilder.DropColumn(
            name: "ContextUsed",
            table: "tasks");
    }
}
