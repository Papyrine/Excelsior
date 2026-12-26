global using System.Collections.Concurrent;
global using System.ComponentModel;
global using System.ComponentModel.DataAnnotations;
global using System.Diagnostics.CodeAnalysis;
global using System.Globalization;
global using System.Linq.Expressions;
global using System.Reflection;
global using System.Runtime.CompilerServices;
global using System.Text.Json;
global using System.Xml.Linq;
global using OfficeOpenXml;
global using OfficeOpenXml.Packaging;
global using OfficeOpenXml.Spreadsheet;
global using Excelsior;
global using JetBrains.Annotations;
global using OfficeOpenXml.Streaming;
// Colour is the one thing wanted out of OfficeOpenXml.Word, and Color here is already the
// spreadsheet one.
global using KitColor = OfficeOpenXml.Word.Color;
global using OfficeOpenXml.Html;
global using Cell = OfficeOpenXml.Spreadsheet.Cell;
global using CellStyle = Excelsior.CellStyle;
global using Color = OfficeOpenXml.Spreadsheet.Color;
global using Column = OfficeOpenXml.Spreadsheet.Column;
global using Font = OfficeOpenXml.Spreadsheet.Font;