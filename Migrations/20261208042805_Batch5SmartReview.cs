using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaraQuiz.Migrations
{
    /// <inheritdoc />
    public partial class Batch5SmartReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BoxNumber",
                table: "ReviewSchedules",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "ConsecutiveFastCorrect",
                table: "ReviewSchedules",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IsMastered",
                table: "ReviewSchedules",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastReviewedAt",
                table: "ReviewSchedules",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NextReviewDate",
                table: "ReviewSchedules",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SubjectId",
                table: "ExamPlans",
                type: "int",
                nullable: true);

            migrationBuilder.AlterColumn<bool>(
                name: "Revealed",
                table: "AttemptAnswers",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false,
                oldClrType: typeof(bool),
                oldType: "tinyint(1)");

            migrationBuilder.AddColumn<int>(
                name: "DurationSeconds",
                table: "AttemptAnswers",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_ExamPlans_SubjectId",
                table: "ExamPlans",
                column: "SubjectId");

            migrationBuilder.AddForeignKey(
                name: "FK_ExamPlans_Subjects_SubjectId",
                table: "ExamPlans",
                column: "SubjectId",
                principalTable: "Subjects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ExamPlans_Subjects_SubjectId",
                table: "ExamPlans");

            migrationBuilder.DropIndex(
                name: "IX_ExamPlans_SubjectId",
                table: "ExamPlans");

            migrationBuilder.DropColumn(
                name: "BoxNumber",
                table: "ReviewSchedules");

            migrationBuilder.DropColumn(
                name: "ConsecutiveFastCorrect",
                table: "ReviewSchedules");

            migrationBuilder.DropColumn(
                name: "IsMastered",
                table: "ReviewSchedules");

            migrationBuilder.DropColumn(
                name: "LastReviewedAt",
                table: "ReviewSchedules");

            migrationBuilder.DropColumn(
                name: "NextReviewDate",
                table: "ReviewSchedules");

            migrationBuilder.DropColumn(
                name: "SubjectId",
                table: "ExamPlans");

            migrationBuilder.DropColumn(
                name: "DurationSeconds",
                table: "AttemptAnswers");

            migrationBuilder.AlterColumn<bool>(
                name: "Revealed",
                table: "AttemptAnswers",
                type: "tinyint(1)",
                nullable: false,
                oldClrType: typeof(bool),
                oldType: "tinyint(1)",
                oldDefaultValue: false);
        }
    }
}
