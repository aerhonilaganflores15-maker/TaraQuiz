using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaraQuiz.Migrations
{
    /// <inheritdoc />
    public partial class Batch3AttemptLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CompletedAt",
                table: "Attempts",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "QuestionId",
                table: "AttemptAnswers",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Revealed",
                table: "AttemptAnswers",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CompletedAt",
                table: "Attempts");

            migrationBuilder.DropColumn(
                name: "QuestionId",
                table: "AttemptAnswers");

            migrationBuilder.DropColumn(
                name: "Revealed",
                table: "AttemptAnswers");
        }
    }
}
