using System;
using System.ComponentModel.DataAnnotations;

namespace DocuWareAdobeSignIntegration.Models;

public class DocumentLayoutPage
{
    // ======================================================
    // PRIMARY KEY
    // ======================================================

    public Guid Id { get; set; } = Guid.NewGuid();


    // ======================================================
    // PARENT DOCUMENT LAYOUT
    // ======================================================

    public Guid DocumentLayoutId { get; set; }


    // ======================================================
    // PAGE INFORMATION
    // ======================================================

    [Range(1, 1000)]
    public int PageNumber { get; set; }


    // ======================================================
    // PAGE DIMENSIONS
    // ======================================================

    // Page dimensions in PDF points.
    // 1 point = 1/72 inch.

    [Range(0.001, 100000)]
    public double PageWidth { get; set; }

    [Range(0.001, 100000)]
    public double PageHeight { get; set; }


    // ======================================================
    // MEASUREMENT UNIT
    // ======================================================

    [Required]
    [RegularExpression(
        "^Points$",
        ErrorMessage = "MeasurementUnit must be Points.")]
    [StringLength(30, MinimumLength = 1)]
    public string MeasurementUnit { get; set; } = "Points";


    // ======================================================
    // PDF PAGE ROTATION
    // ======================================================

    // Only 0, 90, 180 or 270 degrees are supported.

    [Range(0, 270)]
    public int Rotation { get; set; } = 0;


    // ======================================================
    // ORIGINAL PDF MEDIABOX COORDINATES
    // ======================================================

    [Range(-100000, 100000)]
    public double MediaBoxLeft { get; set; }

    [Range(-100000, 100000)]
    public double MediaBoxBottom { get; set; }

    [Range(-100000, 100000)]
    public double MediaBoxRight { get; set; }

    [Range(-100000, 100000)]
    public double MediaBoxTop { get; set; }


    // ======================================================
    // PDF CROPBOX COORDINATES
    // ======================================================

    [Range(-100000, 100000)]
    public double CropBoxLeft { get; set; }

    [Range(-100000, 100000)]
    public double CropBoxBottom { get; set; }

    [Range(-100000, 100000)]
    public double CropBoxRight { get; set; }

    [Range(-100000, 100000)]
    public double CropBoxTop { get; set; }


    // ======================================================
    // NAVIGATION PROPERTY
    // ======================================================

    public DocumentLayout? DocumentLayout { get; set; }
}