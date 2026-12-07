using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaraQuiz.Migrations
{
    /// <inheritdoc />
    public partial class FixQuizRelationships : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AttemptAnswers_Attempts_AttemptId1",
                table: "AttemptAnswers");

            migrationBuilder.DropForeignKey(
                name: "FK_Attempts_AspNetUsers_UserId1",
                table: "Attempts");

            migrationBuilder.DropForeignKey(
                name: "FK_Attempts_QuestionSets_QuestionSetId1",
                table: "Attempts");

            migrationBuilder.DropForeignKey(
                name: "FK_Choices_Questions_QuestionId1",
                table: "Choices");

            migrationBuilder.DropForeignKey(
                name: "FK_Questions_QuestionSets_QuestionSetId1",
                table: "Questions");

            migrationBuilder.DropForeignKey(
                name: "FK_Questions_Topics_TopicId1",
                table: "Questions");

            migrationBuilder.DropForeignKey(
                name: "FK_QuestionSets_AspNetUsers_CreatedByUserId1",
                table: "QuestionSets");

            migrationBuilder.DropForeignKey(
                name: "FK_QuestionSets_Topics_TopicId1",
                table: "QuestionSets");

            migrationBuilder.DropForeignKey(
                name: "FK_Topics_Subjects_SubjectId1",
                table: "Topics");

            migrationBuilder.DropIndex(
                name: "IX_Topics_SubjectId1",
                table: "Topics");

            migrationBuilder.DropIndex(
                name: "IX_QuestionSets_CreatedByUserId1",
                table: "QuestionSets");

            migrationBuilder.DropIndex(
                name: "IX_QuestionSets_TopicId1",
                table: "QuestionSets");

            migrationBuilder.DropIndex(
                name: "IX_Questions_QuestionSetId1",
                table: "Questions");

            migrationBuilder.DropIndex(
                name: "IX_Questions_TopicId1",
                table: "Questions");

            migrationBuilder.DropIndex(
                name: "IX_Choices_QuestionId1",
                table: "Choices");

            migrationBuilder.DropIndex(
                name: "IX_Attempts_QuestionSetId1",
                table: "Attempts");

            migrationBuilder.DropIndex(
                name: "IX_Attempts_UserId1",
                table: "Attempts");

            migrationBuilder.DropIndex(
                name: "IX_AttemptAnswers_AttemptId1",
                table: "AttemptAnswers");

            migrationBuilder.DropColumn(
                name: "SubjectId1",
                table: "Topics");

            migrationBuilder.DropColumn(
                name: "CreatedByUserId1",
                table: "QuestionSets");

            migrationBuilder.DropColumn(
                name: "TopicId1",
                table: "QuestionSets");

            migrationBuilder.DropColumn(
                name: "QuestionSetId1",
                table: "Questions");

            migrationBuilder.DropColumn(
                name: "TopicId1",
                table: "Questions");

            migrationBuilder.DropColumn(
                name: "QuestionId1",
                table: "Choices");

            migrationBuilder.DropColumn(
                name: "QuestionSetId1",
                table: "Attempts");

            migrationBuilder.DropColumn(
                name: "UserId1",
                table: "Attempts");

            migrationBuilder.DropColumn(
                name: "AttemptId1",
                table: "AttemptAnswers");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SubjectId1",
                table: "Topics",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CreatedByUserId1",
                table: "QuestionSets",
                type: "varchar(255)",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "TopicId1",
                table: "QuestionSets",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "QuestionSetId1",
                table: "Questions",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TopicId1",
                table: "Questions",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "QuestionId1",
                table: "Choices",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "QuestionSetId1",
                table: "Attempts",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UserId1",
                table: "Attempts",
                type: "varchar(255)",
                nullable: false,
                defaultValue: "")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "AttemptId1",
                table: "AttemptAnswers",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Topics_SubjectId1",
                table: "Topics",
                column: "SubjectId1");

            migrationBuilder.CreateIndex(
                name: "IX_QuestionSets_CreatedByUserId1",
                table: "QuestionSets",
                column: "CreatedByUserId1");

            migrationBuilder.CreateIndex(
                name: "IX_QuestionSets_TopicId1",
                table: "QuestionSets",
                column: "TopicId1");

            migrationBuilder.CreateIndex(
                name: "IX_Questions_QuestionSetId1",
                table: "Questions",
                column: "QuestionSetId1");

            migrationBuilder.CreateIndex(
                name: "IX_Questions_TopicId1",
                table: "Questions",
                column: "TopicId1");

            migrationBuilder.CreateIndex(
                name: "IX_Choices_QuestionId1",
                table: "Choices",
                column: "QuestionId1");

            migrationBuilder.CreateIndex(
                name: "IX_Attempts_QuestionSetId1",
                table: "Attempts",
                column: "QuestionSetId1");

            migrationBuilder.CreateIndex(
                name: "IX_Attempts_UserId1",
                table: "Attempts",
                column: "UserId1");

            migrationBuilder.CreateIndex(
                name: "IX_AttemptAnswers_AttemptId1",
                table: "AttemptAnswers",
                column: "AttemptId1");

            migrationBuilder.AddForeignKey(
                name: "FK_AttemptAnswers_Attempts_AttemptId1",
                table: "AttemptAnswers",
                column: "AttemptId1",
                principalTable: "Attempts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Attempts_AspNetUsers_UserId1",
                table: "Attempts",
                column: "UserId1",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Attempts_QuestionSets_QuestionSetId1",
                table: "Attempts",
                column: "QuestionSetId1",
                principalTable: "QuestionSets",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Choices_Questions_QuestionId1",
                table: "Choices",
                column: "QuestionId1",
                principalTable: "Questions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Questions_QuestionSets_QuestionSetId1",
                table: "Questions",
                column: "QuestionSetId1",
                principalTable: "QuestionSets",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Questions_Topics_TopicId1",
                table: "Questions",
                column: "TopicId1",
                principalTable: "Topics",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_QuestionSets_AspNetUsers_CreatedByUserId1",
                table: "QuestionSets",
                column: "CreatedByUserId1",
                principalTable: "AspNetUsers",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_QuestionSets_Topics_TopicId1",
                table: "QuestionSets",
                column: "TopicId1",
                principalTable: "Topics",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Topics_Subjects_SubjectId1",
                table: "Topics",
                column: "SubjectId1",
                principalTable: "Subjects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
